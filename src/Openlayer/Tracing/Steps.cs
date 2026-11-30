using System;
using System.Collections.Generic;
using System.Linq;

namespace Openlayer.Tracing
{
    /// <summary>The kind of a step. Serialized as the Python SDK's snake_case step types.</summary>
    public enum StepType
    {
        /// <summary>A call to your own code (the default).</summary>
        UserCall,
        /// <summary>An LLM chat completion.</summary>
        ChatCompletion,
        /// <summary>A chain of calls.</summary>
        Chain,
        /// <summary>An agent run.</summary>
        Agent,
        /// <summary>A tool call.</summary>
        Tool,
        /// <summary>A retrieval (for example, a vector search).</summary>
        Retriever,
    }

    /// <summary>
    /// One step of a trace. A step that starts while another step is active becomes its child.
    /// Dispose the step (or use <c>using</c>) to end it; ending the root step publishes the trace.
    /// </summary>
    public class Step : IDisposable
    {
        private readonly List<Step> _steps = new List<Step>();
        private int _ended;

        internal Step(string name, StepType type, object? inputs, IDictionary<string, object?>? metadata)
        {
            Name = name;
            Type = type;
            Inputs = inputs;
            Metadata = metadata != null
                ? new Dictionary<string, object?>(metadata)
                : new Dictionary<string, object?>();
            StartTime = Clock.NowSeconds();
        }

        /// <summary>The step name.</summary>
        public string Name { get; set; }

        /// <summary>The step id. The root step's id is the trace's inference id.</summary>
        public Guid Id { get; } = Guid.NewGuid();

        /// <summary>The step type.</summary>
        public StepType Type { get; }

        /// <summary>
        /// The step inputs. On the root step, each property of the inputs becomes an input column of
        /// the row, so pass an object or a dictionary (for example <c>new { question }</c>).
        /// </summary>
        public object? Inputs { get; set; }

        /// <summary>The step output. The root step's output is the row's <c>output</c> column.</summary>
        public object? Output { get; set; }

        /// <summary>The expected output, when known.</summary>
        public object? GroundTruth { get; set; }

        /// <summary>Free-form metadata. Root-step metadata also becomes row columns.</summary>
        public IDictionary<string, object?> Metadata { get; }

        /// <summary>Start time, in seconds since the Unix epoch.</summary>
        public double StartTime { get; set; }

        /// <summary>End time, in seconds since the Unix epoch. Set when the step ends.</summary>
        public double? EndTime { get; set; }

        /// <summary>Latency in milliseconds. Computed when the step ends, unless you set it.</summary>
        public double? Latency { get; set; }

        /// <summary>The nested steps.</summary>
        public IReadOnlyList<Step> Steps
        {
            get
            {
                lock (_steps)
                {
                    return _steps.ToList();
                }
            }
        }

        internal Step? Parent { get; set; }

        internal TraceContext? Trace { get; set; }

        internal bool IsEnded => _ended != 0;

        internal void AddChild(Step child)
        {
            lock (_steps)
            {
                _steps.Add(child);
            }
        }

        /// <summary>Set the output and, optionally, merge metadata.</summary>
        public void Log(object? output = null, IDictionary<string, object?>? metadata = null)
        {
            if (output != null)
            {
                Output = output;
            }

            if (metadata != null)
            {
                foreach (var pair in metadata)
                {
                    Metadata[pair.Key] = pair.Value;
                }
            }
        }

        /// <summary>End the step. Ending the root step publishes the trace. Calling it twice has no effect.</summary>
        public void End()
        {
            if (System.Threading.Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }

            EndTime = Clock.NowSeconds();
            if (Latency == null)
            {
                Latency = (EndTime.Value - StartTime) * 1000.0;
            }

            Tracer.OnStepEnded(this);
        }

        /// <summary>Same as <see cref="End"/>.</summary>
        public void Dispose() => End();

        internal virtual void WriteFields(IDictionary<string, object?> fields)
        {
        }

        internal Dictionary<string, object?> ToDictionary()
        {
            var fields = new Dictionary<string, object?>
            {
                ["name"] = Name,
                ["id"] = Id.ToString(),
                ["type"] = TypeName(Type),
                ["inputs"] = Inputs,
                ["output"] = Output,
                ["groundTruth"] = GroundTruth,
                ["metadata"] = Metadata,
                ["steps"] = Steps.Select(s => s.ToDictionary()).ToList(),
                ["latency"] = Latency,
                ["startTime"] = StartTime,
                ["endTime"] = EndTime,
            };
            WriteFields(fields);
            return fields;
        }

        internal static string TypeName(StepType type)
        {
            switch (type)
            {
                case StepType.ChatCompletion: return "chat_completion";
                case StepType.Chain: return "chain";
                case StepType.Agent: return "agent";
                case StepType.Tool: return "tool";
                case StepType.Retriever: return "retriever";
                default: return "user_call";
            }
        }

        internal static Step Create(string name, StepType type, object? inputs, IDictionary<string, object?>? metadata)
        {
            switch (type)
            {
                case StepType.ChatCompletion: return new ChatCompletionStep(name, inputs, metadata);
                case StepType.Agent: return new AgentStep(name, inputs, metadata);
                case StepType.Retriever: return new RetrieverStep(name, inputs, metadata);
                case StepType.Tool: return new ToolStep(name, inputs, metadata);
                default: return new Step(name, type, inputs, metadata);
            }
        }
    }

    /// <summary>An LLM chat completion step.</summary>
    public sealed class ChatCompletionStep : Step
    {
        internal ChatCompletionStep(string name, object? inputs, IDictionary<string, object?>? metadata)
            : base(name, StepType.ChatCompletion, inputs, metadata)
        {
        }

        /// <summary>The model provider, for example <c>OpenAI</c>.</summary>
        public string? Provider { get; set; }

        /// <summary>The model name.</summary>
        public string? Model { get; set; }

        /// <summary>Input (prompt) tokens.</summary>
        public long? PromptTokens { get; set; }

        /// <summary>Output (completion) tokens.</summary>
        public long? CompletionTokens { get; set; }

        /// <summary>Total tokens.</summary>
        public long? Tokens { get; set; }

        /// <summary>Cost in USD, when you know it.</summary>
        public double? Cost { get; set; }

        /// <summary>Model parameters, such as <c>temperature</c>.</summary>
        public IDictionary<string, object?>? ModelParameters { get; set; }

        /// <summary>The raw provider response, when you want to keep it.</summary>
        public object? RawOutput { get; set; }

        /// <summary>Optional per-category token counts (for example <c>input_tokens</c>), priced by the backend.</summary>
        public IDictionary<string, long>? UsageDetails { get; set; }

        internal override void WriteFields(IDictionary<string, object?> fields)
        {
            fields["provider"] = Provider;
            fields["promptTokens"] = PromptTokens;
            fields["completionTokens"] = CompletionTokens;
            fields["tokens"] = Tokens;
            fields["cost"] = Cost;
            fields["model"] = Model;
            fields["modelParameters"] = ModelParameters;
            fields["rawOutput"] = RawOutput;
            if (UsageDetails != null)
            {
                fields["usageDetails"] = UsageDetails;
            }
        }
    }

    /// <summary>An agent step.</summary>
    public sealed class AgentStep : Step
    {
        internal AgentStep(string name, object? inputs, IDictionary<string, object?>? metadata)
            : base(name, StepType.Agent, inputs, metadata)
        {
        }

        /// <summary>The tool the agent chose.</summary>
        public string? Tool { get; set; }

        /// <summary>The action the agent took.</summary>
        public object? Action { get; set; }

        /// <summary>The kind of agent.</summary>
        public string? AgentType { get; set; }

        internal override void WriteFields(IDictionary<string, object?> fields)
        {
            fields["tool"] = Tool;
            fields["action"] = Action;
            fields["agentType"] = AgentType;
        }
    }

    /// <summary>A retrieval step.</summary>
    public sealed class RetrieverStep : Step
    {
        internal RetrieverStep(string name, object? inputs, IDictionary<string, object?>? metadata)
            : base(name, StepType.Retriever, inputs, metadata)
        {
        }

        /// <summary>The retrieved documents.</summary>
        public IList<object?>? Documents { get; set; }

        internal override void WriteFields(IDictionary<string, object?> fields)
        {
            fields["documents"] = Documents;
        }
    }

    /// <summary>A tool call step.</summary>
    public sealed class ToolStep : Step
    {
        internal ToolStep(string name, object? inputs, IDictionary<string, object?>? metadata)
            : base(name, StepType.Tool, inputs, metadata)
        {
        }

        /// <summary>The function name. Defaults to the step name.</summary>
        public string? FunctionName { get; set; }

        /// <summary>The call arguments. Defaults to the step inputs.</summary>
        public object? Arguments { get; set; }

        internal override void WriteFields(IDictionary<string, object?> fields)
        {
            fields["functionName"] = FunctionName ?? Name;
            fields["arguments"] = Arguments ?? Inputs;
        }
    }

    internal static class Clock
    {
        private const long UnixEpochTicks = 621355968000000000L;

        /// <summary>Seconds since the Unix epoch, with sub-millisecond resolution like Python's time.time().</summary>
        public static double NowSeconds() => (DateTime.UtcNow.Ticks - UnixEpochTicks) / (double)TimeSpan.TicksPerSecond;
    }
}
