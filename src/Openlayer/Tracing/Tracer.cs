using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Openlayer.Api.InferencePipelines.Item.DataStream;
using Openlayer.Api.Models;

namespace Openlayer.Tracing
{
    /// <summary>Configuration for <see cref="Tracer"/>. Every value is optional.</summary>
    public sealed class TracerOptions
    {
        /// <summary>API key. Defaults to <c>OPENLAYER_API_KEY</c>.</summary>
        public string? ApiKey { get; set; }

        /// <summary>Inference pipeline that receives the traces. Defaults to <c>OPENLAYER_INFERENCE_PIPELINE_ID</c>.</summary>
        public string? InferencePipelineId { get; set; }

        /// <summary>API base URL. Defaults to <c>OPENLAYER_BASE_URL</c>, then the production URL.</summary>
        public string? BaseUrl { get; set; }

        /// <summary>A client to publish with, instead of one built from the values above.</summary>
        public OpenlayerClient? Client { get; set; }

        /// <summary>
        /// Publish traces. Defaults to <c>true</c>, unless <c>OPENLAYER_DISABLE_PUBLISH</c> is
        /// <c>true</c>, <c>on</c> or <c>1</c>.
        /// </summary>
        public bool? PublishEnabled { get; set; }

        /// <summary>Called for each completed trace, before it is published.</summary>
        public Action<CompletedTrace>? OnTraceCompleted { get; set; }

        /// <summary>Called when a trace cannot be published. Publishing never throws into your code.</summary>
        public Action<CompletedTrace, Exception>? OnPublishError { get; set; }

        /// <summary>
        /// Log what the tracer does: the configuration it resolved, each trace, why a trace is not
        /// published, and each publish request with its status. Defaults to <c>true</c> when
        /// <c>OPENLAYER_LOG=debug</c>. The API key is masked and row values are not logged.
        /// </summary>
        public bool? Debug { get; set; }

        /// <summary>Receives the debug messages. Defaults to stderr.</summary>
        public Action<string>? Logger { get; set; }
    }

    /// <summary>A finished trace: the row and the stream config sent to the inference pipeline.</summary>
    public sealed class CompletedTrace
    {
        internal CompletedTrace(string? inferencePipelineId, IDictionary<string, object?> row, LLMData config)
        {
            InferencePipelineId = inferencePipelineId;
            Row = row;
            Config = config;
        }

        /// <summary>The target inference pipeline, or <c>null</c> when none is configured.</summary>
        public string? InferencePipelineId { get; }

        /// <summary>The row, with the same columns as the Python and TypeScript SDKs.</summary>
        public IDictionary<string, object?> Row { get; }

        /// <summary>The stream config that maps the row's columns.</summary>
        public LLMData Config { get; }
    }

    internal sealed class TraceContext
    {
        public Step? Root;
        public string? InferenceId;
        public string? InferencePipelineId;
        public readonly Dictionary<string, object?> Metadata = new Dictionary<string, object?>();
    }

    /// <summary>
    /// Traces your code and publishes each trace to an Openlayer inference pipeline.
    /// <code>
    /// var answer = await Tracer.TraceAsync("answer", new { question }, async () =>
    /// {
    ///     var docs = await Tracer.TraceAsync("retrieve", new { question }, () => Search(question), StepType.Retriever);
    ///     return await chat.GetResponseAsync(...);   // traced by WithOpenlayerTracing()
    /// });
    /// </code>
    /// Steps nest by async flow, so concurrent requests produce separate traces. The trace is
    /// published in the background when its root step ends; call <see cref="FlushAsync"/> before a
    /// short-lived process exits.
    /// </summary>
    public static class Tracer
    {
        private static readonly AsyncLocal<Step?> s_current = new AsyncLocal<Step?>();
        private static readonly AsyncLocal<string?> s_userId = new AsyncLocal<string?>();
        private static readonly AsyncLocal<string?> s_sessionId = new AsyncLocal<string?>();
        private static readonly ConcurrentDictionary<Task, byte> s_pending = new ConcurrentDictionary<Task, byte>();
        private static readonly object s_lock = new object();
        private static TracerOptions s_options = new TracerOptions();
        private static OpenlayerClient? s_client;
        private static bool s_clientFailed;
        private static bool s_configLogged;
        private static int s_exitHookRegistered;

        /// <summary>Replace the tracer configuration.</summary>
        public static void Configure(TracerOptions options)
        {
            lock (s_lock)
            {
                s_options = options ?? throw new ArgumentNullException(nameof(options));
                s_client = null;
                s_clientFailed = false;
                s_configLogged = false;
            }
        }

        /// <summary>The active step in the current async flow, or <c>null</c>.</summary>
        public static Step? CurrentStep => s_current.Value;

        /// <summary>
        /// Start a step. It becomes a child of the active step, or the root of a new trace. End it
        /// with <c>Dispose</c> (or <c>using</c>) in the same method that started it.
        /// </summary>
        public static Step StartStep(
            string name,
            StepType type = StepType.UserCall,
            object? inputs = null,
            IDictionary<string, object?>? metadata = null,
            string? inferencePipelineId = null)
        {
            var step = CreateStep(name, type, inputs, metadata, inferencePipelineId);
            s_current.Value = step;
            return step;
        }

        /// <summary>Run <paramref name="fn"/> in a step and record its return value as the output.</summary>
        public static async Task<T> TraceAsync<T>(
            string name, object? inputs, Func<Task<T>> fn, StepType type = StepType.UserCall,
            IDictionary<string, object?>? metadata = null)
        {
            if (fn == null) throw new ArgumentNullException(nameof(fn));
            using (var step = StartStep(name, type, inputs, metadata))
            {
                try
                {
                    var result = await fn().ConfigureAwait(false);
                    step.Output = result;
                    return result;
                }
                catch (Exception ex)
                {
                    step.Metadata["Exceptions"] = ErrorText(ex);
                    throw;
                }
            }
        }

        /// <summary>Run <paramref name="fn"/> in a step.</summary>
        public static async Task TraceAsync(
            string name, object? inputs, Func<Task> fn, StepType type = StepType.UserCall,
            IDictionary<string, object?>? metadata = null)
        {
            if (fn == null) throw new ArgumentNullException(nameof(fn));
            using (var step = StartStep(name, type, inputs, metadata))
            {
                try
                {
                    await fn().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    step.Metadata["Exceptions"] = ErrorText(ex);
                    throw;
                }
            }
        }

        /// <summary>Run <paramref name="fn"/> in a step and record its return value as the output.</summary>
        public static T Trace<T>(
            string name, object? inputs, Func<T> fn, StepType type = StepType.UserCall,
            IDictionary<string, object?>? metadata = null)
        {
            if (fn == null) throw new ArgumentNullException(nameof(fn));
            using (var step = StartStep(name, type, inputs, metadata))
            {
                try
                {
                    var result = fn();
                    step.Output = result;
                    return result;
                }
                catch (Exception ex)
                {
                    step.Metadata["Exceptions"] = ErrorText(ex);
                    throw;
                }
            }
        }

        /// <summary>Run <paramref name="fn"/> in a step.</summary>
        public static void Trace(
            string name, object? inputs, Action fn, StepType type = StepType.UserCall,
            IDictionary<string, object?>? metadata = null)
        {
            if (fn == null) throw new ArgumentNullException(nameof(fn));
            Trace<object?>(name, inputs, () => { fn(); return null; }, type, metadata);
        }

        /// <summary>
        /// Record a chat completion that you called yourself, as a child of the active step (or as
        /// its own trace).
        /// </summary>
        public static ChatCompletionStep AddChatCompletionStep(
            string name, object? inputs, object? output, string? provider = null, string? model = null,
            long? promptTokens = null, long? completionTokens = null, long? totalTokens = null,
            double? cost = null, double? latencyMs = null, IDictionary<string, object?>? modelParameters = null,
            IDictionary<string, object?>? metadata = null)
        {
            var step = (ChatCompletionStep)CreateStep(name, StepType.ChatCompletion, inputs, metadata, null);
            step.Output = output;
            step.Provider = provider;
            step.Model = model;
            step.PromptTokens = promptTokens;
            step.CompletionTokens = completionTokens;
            step.Tokens = totalTokens ?? (promptTokens.HasValue || completionTokens.HasValue
                ? (promptTokens ?? 0) + (completionTokens ?? 0)
                : (long?)null);
            step.Cost = cost;
            step.ModelParameters = modelParameters;
            if (latencyMs.HasValue)
            {
                step.Latency = latencyMs;
                step.StartTime -= latencyMs.Value / 1000.0;
            }

            step.End();
            return step;
        }

        /// <summary>
        /// Add metadata to the current trace. Trace metadata becomes row columns. Has no effect
        /// outside a trace.
        /// </summary>
        public static void UpdateCurrentTrace(IDictionary<string, object?>? metadata = null, string? inferenceId = null)
        {
            var trace = s_current.Value?.Trace;
            if (trace == null)
            {
                return;
            }

            lock (trace)
            {
                if (metadata != null)
                {
                    foreach (var pair in metadata)
                    {
                        trace.Metadata[pair.Key] = pair.Value;
                    }
                }

                if (inferenceId != null)
                {
                    trace.InferenceId = inferenceId;
                }
            }
        }

        /// <summary>
        /// Set the user of the traces started in the current async flow. The value becomes the
        /// <c>user_id</c> column. Pass <c>null</c> to clear it.
        /// </summary>
        public static void SetUserId(string? userId) => s_userId.Value = userId;

        /// <summary>
        /// Set the session of the traces started in the current async flow. The value becomes the
        /// <c>session_id</c> column. Pass <c>null</c> to clear it.
        /// </summary>
        public static void SetSessionId(string? sessionId) => s_sessionId.Value = sessionId;

        /// <summary>Wait until the traces that are being published are sent.</summary>
        public static async Task FlushAsync(TimeSpan? timeout = null)
        {
            var pending = s_pending.Keys.ToArray();
            if (pending.Length == 0)
            {
                return;
            }

            var all = Task.WhenAll(pending);
            if (timeout.HasValue)
            {
                await Task.WhenAny(all, Task.Delay(timeout.Value)).ConfigureAwait(false);
            }
            else
            {
                await all.ConfigureAwait(false);
            }
        }

        // Same key and text as the Python SDK, so dashboards and filters match across SDKs.
        internal static string ErrorText(Exception ex) => string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message;

        /// <summary>
        /// Create a step without making it the active step. Used for steps that end in a different
        /// async flow, such as a streamed chat completion.
        /// </summary>
        internal static Step CreateStep(
            string name, StepType type, object? inputs, IDictionary<string, object?>? metadata,
            string? inferencePipelineId)
        {
            var step = Step.Create(name, type, inputs, metadata);
            var parent = s_current.Value;
            while (parent != null && parent.IsEnded)
            {
                // A step that was not disposed in its own flow can stay current; skip it.
                parent = parent.Parent;
            }

            if (parent == null)
            {
                var options = s_options;
                if (DebugLog.IsEnabled(options.Debug))
                {
                    LogConfigOnce(options);
                    DebugLog.Write(options.Logger, $"trace started: root step '{name}' ({type})");
                }

                step.Trace = new TraceContext { Root = step, InferencePipelineId = inferencePipelineId };
                if (s_userId.Value != null)
                {
                    step.Trace.Metadata["user_id"] = s_userId.Value;
                }

                if (s_sessionId.Value != null)
                {
                    step.Trace.Metadata["session_id"] = s_sessionId.Value;
                }
            }
            else
            {
                step.Parent = parent;
                step.Trace = parent.Trace;
                parent.AddChild(step);
            }

            return step;
        }

        internal static void OnStepEnded(Step step)
        {
            if (ReferenceEquals(s_current.Value, step))
            {
                s_current.Value = step.Parent;
            }

            var trace = step.Trace;
            if (trace == null || !ReferenceEquals(trace.Root, step))
            {
                return;
            }

            TracerOptions options;
            lock (s_lock)
            {
                options = s_options;
            }

            var debug = DebugLog.IsEnabled(options.Debug);
            CompletedTrace completed;
            try
            {
                completed = BuildCompletedTrace(trace, options);
            }
            catch (Exception ex)
            {
                if (debug) DebugLog.Write(options.Logger, $"trace '{step.Name}' dropped: could not build the row: {ex}");
                return;
            }

            var inferenceId = completed.Row["inferenceId"];
            if (debug)
            {
                DebugLog.Write(options.Logger,
                    $"trace completed: '{step.Name}', inferenceId {inferenceId}, latency {(completed.Row["latency"] is double ms ? ms.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "?")} ms, " +
                    $"columns [{string.Join(", ", completed.Row.Keys)}]");
            }

            try
            {
                options.OnTraceCompleted?.Invoke(completed);
            }
            catch (Exception ex)
            {
                if (debug) DebugLog.Write(options.Logger, $"OnTraceCompleted threw: {ex}");
            }

            if (!IsPublishEnabled(options))
            {
                if (debug) DebugLog.Write(options.Logger, $"trace {inferenceId} not published: {PublishDisabledReason(options)}");
                return;
            }

            if (string.IsNullOrWhiteSpace(completed.InferencePipelineId))
            {
                if (debug)
                {
                    DebugLog.Write(options.Logger,
                        $"trace {inferenceId} not published: no inference pipeline id. Set OPENLAYER_INFERENCE_PIPELINE_ID or TracerOptions.InferencePipelineId.");
                }

                return;
            }

            if (debug)
            {
                RegisterExitHook();
            }

            var task = Task.Run(() => PublishAsync(completed, options));
            s_pending.TryAdd(task, 0);
            task.ContinueWith(t => s_pending.TryRemove(t, out _), TaskScheduler.Default);
        }

        private static CompletedTrace BuildCompletedTrace(TraceContext trace, TracerOptions options)
        {
            var root = trace.Root!;
            var rootDict = root.ToDictionary();
            var row = new Dictionary<string, object?>
            {
                ["inferenceTimestamp"] = (long)Math.Floor(root.StartTime),
                ["inferenceId"] = trace.InferenceId ?? root.Id.ToString(),
                ["output"] = root.Output,
                ["latency"] = root.Latency,
                ["cost"] = rootDict.TryGetValue("cost", out var cost) ? cost ?? 0 : 0,
                ["tokens"] = rootDict.TryGetValue("tokens", out var tokens) ? tokens ?? 0 : 0,
                ["steps"] = new List<object?> { rootDict },
            };

            foreach (var pair in root.Metadata)
            {
                row[pair.Key] = pair.Value;
            }

            lock (trace)
            {
                foreach (var pair in trace.Metadata)
                {
                    row[pair.Key] = pair.Value;
                }
            }

            if (root.GroundTruth != null)
            {
                row["groundTruth"] = root.GroundTruth;
            }

            var inputs = TraceJson.InputsAsDictionary(root.Inputs);
            foreach (var pair in inputs)
            {
                row[pair.Key] = pair.Value;
            }

            var config = new LLMData
            {
                OutputColumnName = "output",
                InputVariableNames = inputs.Keys.ToList(),
                LatencyColumnName = "latency",
                CostColumnName = "cost",
                TimestampColumnName = "inferenceTimestamp",
                InferenceIdColumnName = "inferenceId",
                NumOfTokenColumnName = "tokens",
            };
            if (row.ContainsKey("user_id")) config.UserIdColumnName = "user_id";
            if (row.ContainsKey("session_id")) config.SessionIdColumnName = "session_id";
            if (row.ContainsKey("groundTruth")) config.GroundTruthColumnName = "groundTruth";
            if (row.ContainsKey("context")) config.ContextColumnName = "context";

            var pipelineId = trace.InferencePipelineId
                ?? options.InferencePipelineId
                ?? Environment.GetEnvironmentVariable("OPENLAYER_INFERENCE_PIPELINE_ID");
            return new CompletedTrace(pipelineId, row, config);
        }

        private static async Task PublishAsync(CompletedTrace completed, TracerOptions options)
        {
            var debug = DebugLog.IsEnabled(options.Debug);
            var inferenceId = completed.Row["inferenceId"];
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var client = GetClient(options);
                if (client == null)
                {
                    if (debug) DebugLog.Write(options.Logger, $"trace {inferenceId} not published: there is no client (see the 'cannot create a client' message above)");
                    return;
                }

                if (!Guid.TryParse(completed.InferencePipelineId, out var pipelineId))
                {
                    throw new OpenlayerException($"The inference pipeline id '{completed.InferencePipelineId}' is not a GUID.");
                }

                var body = new DataStreamPostRequestBody
                {
                    Config = new DataStreamPostRequestBody.DataStreamPostRequestBody_config { LLMData = completed.Config },
                    Rows = new List<DataStreamPostRequestBody_rows>
                    {
                        new DataStreamPostRequestBody_rows { AdditionalData = TraceJson.ToAdditionalData(completed.Row) },
                    },
                };
                if (debug) DebugLog.Write(options.Logger, $"publishing trace {inferenceId} to pipeline {pipelineId}");
                var response = await client.InferencePipelines[pipelineId].DataStream.PostAsync(body).ConfigureAwait(false);
                if (debug)
                {
                    DebugLog.Write(options.Logger,
                        $"published trace {inferenceId} to pipeline {pipelineId} in {watch.ElapsedMilliseconds} ms (response success: {response?.Success?.ToString() ?? "<none>"})");
                }
            }
            catch (Exception ex)
            {
                if (debug)
                {
                    var status = ex is Microsoft.Kiota.Abstractions.ApiException api ? $" HTTP {api.ResponseStatusCode}." : string.Empty;
                    DebugLog.Write(options.Logger,
                        $"could not publish trace {inferenceId} to pipeline {completed.InferencePipelineId} after {watch.ElapsedMilliseconds} ms.{status} {ex.GetType().FullName}: {ex.Message}");
                }

                try
                {
                    options.OnPublishError?.Invoke(completed, ex);
                }
                catch (Exception callbackError)
                {
                    if (debug) DebugLog.Write(options.Logger, $"OnPublishError threw: {callbackError}");
                }
            }
        }

        private static OpenlayerClient? GetClient(TracerOptions options)
        {
            if (options.Client != null)
            {
                return options.Client;
            }

            lock (s_lock)
            {
                if (s_client != null || s_clientFailed)
                {
                    return s_client;
                }

                try
                {
                    s_client = new OpenlayerClient(new OpenlayerClientOptions
                    {
                        ApiKey = options.ApiKey,
                        BaseUrl = options.BaseUrl,
                        Debug = options.Debug,
                        Logger = options.Logger,
                    });
                }
                catch (OpenlayerException ex)
                {
                    s_clientFailed = true;
                    if (DebugLog.IsEnabled(options.Debug))
                    {
                        DebugLog.Write(options.Logger, $"cannot create a client, so no trace is published: {ex.Message}");
                    }
                }

                return s_client;
            }
        }

        private static string PublishDisabledReason(TracerOptions options) =>
            options.PublishEnabled.HasValue
                ? "TracerOptions.PublishEnabled is false"
                : $"OPENLAYER_DISABLE_PUBLISH is '{Environment.GetEnvironmentVariable("OPENLAYER_DISABLE_PUBLISH")}'";

        /// <summary>Log the resolved configuration once per <see cref="Configure"/>.</summary>
        private static void LogConfigOnce(TracerOptions options)
        {
            lock (s_lock)
            {
                if (s_configLogged)
                {
                    return;
                }

                s_configLogged = true;
            }

            string pipeline;
            if (options.InferencePipelineId != null)
            {
                pipeline = $"{options.InferencePipelineId} (from TracerOptions)";
            }
            else
            {
                var env = Environment.GetEnvironmentVariable("OPENLAYER_INFERENCE_PIPELINE_ID");
                pipeline = string.IsNullOrWhiteSpace(env) ? "<missing>" : $"{env} (from OPENLAYER_INFERENCE_PIPELINE_ID)";
            }

            string client;
            if (options.Client != null)
            {
                client = "custom client from TracerOptions.Client";
            }
            else
            {
                var apiKey = options.ApiKey ?? Environment.GetEnvironmentVariable("OPENLAYER_API_KEY");
                var baseUrl = options.BaseUrl ?? Environment.GetEnvironmentVariable("OPENLAYER_BASE_URL") ?? OpenlayerClient.DefaultBaseUrl;
                client = $"API key {DebugLog.Mask(apiKey)}, base URL {baseUrl}";
            }

            var publish = IsPublishEnabled(options) ? "enabled" : "disabled (" + PublishDisabledReason(options) + ")";
            DebugLog.Write(options.Logger,
                $"tracer config: SDK {OpenlayerClient.Version}, pipeline {pipeline}, {client}, publish {publish}");
        }

        /// <summary>
        /// In debug mode, warn when the process exits while traces are still being sent. This is a
        /// common reason why a short-lived process sends no data.
        /// </summary>
        private static void RegisterExitHook()
        {
            if (Interlocked.Exchange(ref s_exitHookRegistered, 1) != 0)
            {
                return;
            }

            AppDomain.CurrentDomain.ProcessExit += (_, __) =>
            {
                var options = s_options;
                var pending = s_pending.Count;
                if (pending > 0 && DebugLog.IsEnabled(options.Debug))
                {
                    DebugLog.Write(options.Logger,
                        $"the process is exiting while {pending} trace(s) are still being sent. Call 'await Tracer.FlushAsync()' before exit.");
                }
            };
        }

        private static bool IsPublishEnabled(TracerOptions options)
        {
            if (options.PublishEnabled.HasValue)
            {
                return options.PublishEnabled.Value;
            }

            var disable = Environment.GetEnvironmentVariable("OPENLAYER_DISABLE_PUBLISH")?.Trim().ToLowerInvariant();
            return !(disable == "true" || disable == "on" || disable == "1");
        }
    }
}
