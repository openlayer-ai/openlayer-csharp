using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Openlayer.Tracing;

namespace Openlayer.Tests;

[CollectionDefinition("Tracer", DisableParallelization = true)]
public class TracerCollection { }

[Collection("Tracer")]
public class TracerTests
{
    private static readonly string PipelineId = "182bd5e5-6e1a-4fe4-a799-aa6d9a6ab26e";

    private static List<CompletedTrace> Capture(bool publish = false, OpenlayerClient? client = null)
    {
        var traces = new List<CompletedTrace>();
        Tracer.Configure(new TracerOptions
        {
            InferencePipelineId = PipelineId,
            PublishEnabled = publish,
            Client = client,
            OnTraceCompleted = t => { lock (traces) traces.Add(t); },
        });
        return traces;
    }

    private static List<Dictionary<string, object?>> Steps(CompletedTrace t) =>
        ((List<object?>)t.Row["steps"]!).Cast<Dictionary<string, object?>>().ToList();

    private static List<Dictionary<string, object?>> Children(Dictionary<string, object?> step) =>
        ((List<Dictionary<string, object?>>)step["steps"]!);

    [Fact]
    public async Task Nested_steps_make_one_trace_with_python_columns()
    {
        var traces = Capture();
        var answer = await Tracer.TraceAsync("answer", new { question = "why?" }, async () =>
        {
            var docs = await Tracer.TraceAsync("retrieve", new { query = "why?" },
                () => Task.FromResult(new[] { "doc" }), StepType.Retriever);
            await Task.Delay(5);
            return "because " + docs[0];
        });

        Assert.Equal("because doc", answer);
        var t = Assert.Single(traces);
        Assert.Equal("because doc", t.Row["output"]);
        Assert.Equal("why?", ((JsonElement)t.Row["question"]!).GetString());
        Assert.Equal(new[] { "question" }, t.Config.InputVariableNames);
        Assert.Equal("inferenceTimestamp", t.Config.TimestampColumnName);
        Assert.Equal("inferenceId", t.Config.InferenceIdColumnName);
        Assert.True((double)t.Row["latency"]! >= 5);

        var root = Assert.Single(Steps(t));
        Assert.Equal("user_call", root["type"]);
        Assert.Equal(root["id"], t.Row["inferenceId"]);
        var child = Assert.Single(Children(root));
        Assert.Equal("retriever", child["type"]);
        Assert.Equal("retrieve", child["name"]);
        Assert.Null(Tracer.CurrentStep);
    }

    [Fact]
    public async Task Parallel_children_nest_under_the_same_root_and_traces_stay_separate()
    {
        var traces = Capture();
        await Task.WhenAll(Enumerable.Range(0, 2).Select(i => Tracer.TraceAsync($"req{i}", null, async () =>
        {
            await Task.WhenAll(
                Tracer.TraceAsync("a", null, () => Task.Delay(5)),
                Tracer.TraceAsync("b", null, () => Task.Delay(5)));
        })));

        Assert.Equal(2, traces.Count);
        foreach (var t in traces)
        {
            Assert.Equal(new[] { "a", "b" }, Children(Steps(t)[0]).Select(s => (string)s["name"]!).OrderBy(n => n));
        }
    }

    [Fact]
    public void Errors_are_recorded_and_rethrown()
    {
        var traces = Capture();
        Assert.Throws<InvalidOperationException>(() =>
            Tracer.Trace<int>("fails", null, () => throw new InvalidOperationException("boom")));
        var t = Assert.Single(traces);
        Assert.Equal("boom", t.Row["Exceptions"]);
    }

    [Fact]
    public void Tool_steps_send_function_name_and_arguments()
    {
        var traces = Capture();
        Tracer.Trace("root", null, () => Tracer.Trace("calculator", new { expression = "1+1" }, () => 2, StepType.Tool));
        var tool = Children(Steps(Assert.Single(traces))[0]).Single();
        Assert.Equal("tool", tool["type"]);
        Assert.Equal("calculator", tool["functionName"]);
        Assert.NotNull(tool["arguments"]);
    }

    [Fact]
    public void User_session_and_trace_metadata_become_columns()
    {
        var traces = Capture();
        Tracer.SetUserId("u1");
        Tracer.SetSessionId("s1");
        try
        {
            Tracer.Trace("root", new Dictionary<string, object?> { ["q"] = 1 }, () =>
            {
                Tracer.UpdateCurrentTrace(new Dictionary<string, object?> { ["env"] = "test" });
            });
        }
        finally
        {
            Tracer.SetUserId(null);
            Tracer.SetSessionId(null);
        }

        var t = Assert.Single(traces);
        Assert.Equal("u1", t.Row["user_id"]);
        Assert.Equal("s1", t.Row["session_id"]);
        Assert.Equal("test", t.Row["env"]);
        Assert.Equal("user_id", t.Config.UserIdColumnName);
        Assert.Equal("session_id", t.Config.SessionIdColumnName);
    }

    [Fact]
    public async Task Chat_client_records_model_tokens_and_output()
    {
        var traces = Capture();
        IChatClient chat = new FakeChatClient().WithOpenlayerTracing();
        await Tracer.TraceAsync("root", new { q = "hi" }, async () =>
            (await chat.GetResponseAsync("hi", new ChatOptions { Temperature = 0.5f })).Text);

        var step = Children(Steps(Assert.Single(traces))[0]).Single();
        Assert.Equal("chat_completion", step["type"]);
        Assert.Equal("OpenAI Chat Completion", step["name"]);
        Assert.Equal("OpenAI", step["provider"]);
        Assert.Equal("gpt-test", step["model"]);
        Assert.Equal(3L, step["promptTokens"]);
        Assert.Equal(2L, step["completionTokens"]);
        Assert.Equal(5L, step["tokens"]);
        Assert.Equal("hello", step["output"]);
        Assert.Equal(0.5f, ((IDictionary<string, object?>)step["modelParameters"]!)["temperature"]);
    }

    [Fact]
    public async Task Streaming_chat_outside_a_trace_is_its_own_trace()
    {
        var traces = Capture();
        IChatClient chat = new FakeChatClient().WithOpenlayerTracing();
        var text = new StringBuilder();
        await foreach (var u in chat.GetStreamingResponseAsync("hi"))
        {
            text.Append(u.Text);
        }

        Assert.Equal("hello", text.ToString());
        var t = Assert.Single(traces);
        var root = Steps(t)[0];
        Assert.Equal("chat_completion", root["type"]);
        Assert.Equal("hello", root["output"]);
        Assert.Equal(5L, t.Row["tokens"]);
        Assert.True(((IDictionary<string, object?>)root["metadata"]!).ContainsKey("timeToFirstToken"));
    }

    [Fact]
    public async Task Publish_posts_the_row_and_config_to_the_data_stream()
    {
        var handler = new RecordingHandler();
        var client = new OpenlayerClient(new OpenlayerClientOptions
        {
            ApiKey = "k",
            BaseUrl = "https://example.test/v1",
            HttpClient = new HttpClient(handler),
        });
        Capture(publish: true, client: client);

        Tracer.Trace("root", new { question = "q" }, () => "a");
        await Tracer.FlushAsync(TimeSpan.FromSeconds(10));

        var request = Assert.Single(handler.Requests);
        Assert.Equal($"https://example.test/v1/inference-pipelines/{PipelineId}/data-stream", request.Uri);
        using var body = JsonDocument.Parse(request.Body);
        var config = body.RootElement.GetProperty("config");
        Assert.Equal("output", config.GetProperty("outputColumnName").GetString());
        Assert.Equal("question", config.GetProperty("inputVariableNames")[0].GetString());
        var row = body.RootElement.GetProperty("rows")[0];
        Assert.Equal("a", row.GetProperty("output").GetString());
        Assert.Equal("q", row.GetProperty("question").GetString());
        var step = row.GetProperty("steps")[0];
        Assert.Equal("user_call", step.GetProperty("type").GetString());
        Assert.Equal("q", step.GetProperty("inputs").GetProperty("question").GetString());
        Assert.True(step.GetProperty("startTime").GetDouble() > 1_600_000_000);
    }

    [Fact]
    public void Publish_disabled_by_environment_sends_nothing()
    {
        var handler = new RecordingHandler();
        var client = new OpenlayerClient(new OpenlayerClientOptions { ApiKey = "k", HttpClient = new HttpClient(handler) });
        Tracer.Configure(new TracerOptions { InferencePipelineId = PipelineId, Client = client });
        Environment.SetEnvironmentVariable("OPENLAYER_DISABLE_PUBLISH", "true");
        try
        {
            Tracer.Trace("root", null, () => 1);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENLAYER_DISABLE_PUBLISH", null);
        }

        Assert.Empty(handler.Requests);
    }

    private static List<string> CaptureDebug(TracerOptions options)
    {
        var lines = new List<string>();
        options.Logger = line => { lock (lines) lines.Add(line); };
        Tracer.Configure(options);
        return lines;
    }

    private static string Joined(List<string> lines)
    {
        lock (lines) return string.Join("\n", lines);
    }

    [Fact]
    public void Debug_is_off_by_default()
    {
        Environment.SetEnvironmentVariable("OPENLAYER_LOG", null);
        var lines = CaptureDebug(new TracerOptions { PublishEnabled = false });

        Tracer.Trace("root", null, () => 1);

        Assert.Empty(lines);
    }

    [Fact]
    public void Debug_explains_a_missing_pipeline_id()
    {
        var previous = Environment.GetEnvironmentVariable("OPENLAYER_INFERENCE_PIPELINE_ID");
        Environment.SetEnvironmentVariable("OPENLAYER_INFERENCE_PIPELINE_ID", null);
        Environment.SetEnvironmentVariable("OPENLAYER_LOG", "debug");
        try
        {
            var lines = CaptureDebug(new TracerOptions { ApiKey = "sk-test-1234567890abcd", PublishEnabled = true });

            Tracer.Trace("root", new { question = "q" }, () => "a");

            var log = Joined(lines);
            Assert.All(lines, l => Assert.StartsWith("[openlayer] ", l));
            Assert.Contains("tracer config:", log);
            Assert.Contains("pipeline <missing>", log);
            Assert.Contains("API key ...abcd", log);
            Assert.DoesNotContain("sk-test", log);
            Assert.Contains("trace started: root step 'root'", log);
            Assert.Contains("trace completed: 'root'", log);
            Assert.Contains("question", log);
            Assert.Contains("not published: no inference pipeline id", log);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENLAYER_LOG", null);
            Environment.SetEnvironmentVariable("OPENLAYER_INFERENCE_PIPELINE_ID", previous);
        }
    }

    [Fact]
    public void Debug_explains_disabled_publishing()
    {
        var lines = CaptureDebug(new TracerOptions { Debug = true, InferencePipelineId = PipelineId, PublishEnabled = false });

        Tracer.Trace("root", null, () => 1);

        Assert.Contains("not published: TracerOptions.PublishEnabled is false", Joined(lines));
    }

    [Fact]
    public async Task Debug_logs_a_successful_publish()
    {
        var client = new OpenlayerClient(new OpenlayerClientOptions { ApiKey = "k", HttpClient = new HttpClient(new RecordingHandler()) });
        var lines = CaptureDebug(new TracerOptions { Debug = true, InferencePipelineId = PipelineId, Client = client });

        Tracer.Trace("root", null, () => 1);
        await Tracer.FlushAsync(TimeSpan.FromSeconds(10));

        var log = Joined(lines);
        Assert.Contains($"publishing trace", log);
        Assert.Contains($"published trace", log);
        Assert.Contains("response success: True", log);
    }

    [Fact]
    public async Task Debug_logs_a_failed_publish_with_the_status()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized, "{\"error\":\"invalid key\"}");
        var client = new OpenlayerClient(new OpenlayerClientOptions { ApiKey = "k", HttpClient = new HttpClient(handler) });
        Exception? reported = null;
        var lines = CaptureDebug(new TracerOptions
        {
            Debug = true,
            InferencePipelineId = PipelineId,
            Client = client,
            OnPublishError = (_, ex) => reported = ex,
        });

        Tracer.Trace("root", null, () => 1);
        await Tracer.FlushAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(reported);
        var log = Joined(lines);
        Assert.Contains("could not publish trace", log);
        Assert.Contains("HTTP 401", log);
    }

    [Fact]
    public async Task Debug_http_handler_logs_the_status_and_error_body_but_not_headers()
    {
        var lines = new List<string>();
        var handler = new DebugLog.HttpHandler(lines.Add)
        {
            InnerHandler = new RecordingHandler(HttpStatusCode.NotFound, "{\"error\":\"pipeline not found\"}"),
        };
        using var http = new HttpClient(handler);
        var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/v1/inference-pipelines/x/data-stream")
        {
            Content = new StringContent("{}"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret-key");

        var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("pipeline not found", await response.Content.ReadAsStringAsync());
        var line = Assert.Single(lines);
        Assert.Contains("HTTP POST https://example.test/v1/inference-pipelines/x/data-stream -> 404 NotFound", line);
        Assert.Contains("request body 2 bytes", line);
        Assert.Contains("pipeline not found", line);
        Assert.DoesNotContain("secret-key", line);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public RecordingHandler(HttpStatusCode status = HttpStatusCode.OK, string body = "{\"success\":true}")
        {
            _status = status;
            _body = body;
        }

        public ConcurrentQueue<(string Uri, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((request.RequestUri!.ToString(), body));
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class FakeChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "hello"))
            {
                ModelId = "gpt-test",
                Usage = new UsageDetails { InputTokenCount = 3, OutputTokenCount = 2, TotalTokenCount = 5 },
            });

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "hel") { ModelId = "gpt-test" };
            yield return new ChatResponseUpdate(ChatRole.Assistant, "lo");
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 2, TotalTokenCount = 5 })] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("openai", null, "gpt-default") : null;

        public void Dispose() { }
    }
}
