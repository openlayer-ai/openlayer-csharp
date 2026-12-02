# Openlayer C# / .NET library

The official C# / .NET library for the [Openlayer](https://www.openlayer.com) REST API — the Evaluation Platform for AI.

Targets `net8.0` and `netstandard2.0` (so .NET Framework 4.6.2+ works too).

> **Preview.** This SDK is pre-1.0. Its API layer is generated from the Openlayer OpenAPI spec, and class and method names can change in any `0.x` release.

## Install

```sh
dotnet add package Openlayer
```

## Usage

```csharp
using Openlayer;
using Openlayer.Api.InferencePipelines.Item.DataStream;
using Openlayer.Api.Models;

var client = new OpenlayerClient(); // reads OPENLAYER_API_KEY

var response = await client.InferencePipelines[pipelineId].DataStream.PostAsync(new DataStreamPostRequestBody
{
    Config = new DataStreamPostRequestBody.DataStreamPostRequestBody_config
    {
        LLMData = new LLMData
        {
            InputVariableNames = new() { "user_query" },
            OutputColumnName = "output",
            NumOfTokenColumnName = "tokens",
            CostColumnName = "cost",
            TimestampColumnName = "timestamp",
        },
    },
    Rows = new()
    {
        new DataStreamPostRequestBody_rows
        {
            AdditionalData = new Dictionary<string, object>
            {
                ["user_query"] = "what is the meaning of life?",
                ["output"] = "42",
                ["tokens"] = 7,
                ["cost"] = 0.02,
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            },
        },
    },
});
```

The full example is in [`examples/StreamData`](examples/StreamData/Program.cs).

The client is a tree that follows the REST paths:

| REST | C# |
|---|---|
| `GET /projects` | `client.Projects.GetAsync()` |
| `POST /projects` | `client.Projects.PostAsync(project)` |
| `GET /projects/{id}/inference-pipelines` | `client.Projects[id].InferencePipelines.GetAsync()` |
| `GET /inference-pipelines/{id}` | `client.InferencePipelines[id].GetAsync()` |
| `POST /inference-pipelines/{id}/data-stream` | `client.InferencePipelines[id].DataStream.PostAsync(body)` |
| `GET /versions/{id}/results` | `client.Versions[id].Results.GetAsync()` |

Query parameters go in the configuration callback:

```csharp
var page = await client.Projects.GetAsync(c => { c.QueryParameters.Name = "churn"; c.QueryParameters.PerPage = 50; });
```

## Tracing

Trace your LLM app, and each request becomes a trace in an Openlayer inference pipeline: inputs,
output, nested steps, model, tokens and latency. The rows have the same columns as the Python and
TypeScript SDKs, so the same tests and dashboards apply.

```sh
export OPENLAYER_API_KEY=...
export OPENLAYER_INFERENCE_PIPELINE_ID=...
```

```csharp
using Microsoft.Extensions.AI;
using Openlayer.Tracing;

// Any Microsoft.Extensions.AI chat client (OpenAI, Azure OpenAI, Ollama, ...). Each call becomes a
// chat completion step with the model, the token counts and the model parameters.
IChatClient chat = new OpenAI.Chat.ChatClient("gpt-4o-mini", openAiKey).AsIChatClient().WithOpenlayerTracing();

var answer = await Tracer.TraceAsync("answer", new { question }, async () =>
{
    var docs = await Tracer.TraceAsync("retrieve", new { question }, () => SearchAsync(question), StepType.Retriever);
    var response = await chat.GetResponseAsync($"Context: {string.Join("\n", docs)}\n\nQuestion: {question}");
    return response.Text;
});

await Tracer.FlushAsync(); // before a short-lived process exits
```

- **Steps nest by async flow.** A step that starts inside another step is its child; concurrent
  requests are separate traces. The root step's inputs become the row's input columns, and its
  return value is the `output` column.
- **Manual steps:** `using var step = Tracer.StartStep("rerank", StepType.Tool, inputs); ... step.Output = result;`
  (dispose it in the method that started it). Record an LLM call that you made yourself with
  `Tracer.AddChatCompletionStep(...)`.
- **Users and sessions:** `Tracer.SetUserId("u1")` and `Tracer.SetSessionId("s1")` fill the
  `user_id` / `session_id` columns. `Tracer.UpdateCurrentTrace(metadata)` adds trace columns.
- **Publishing** runs in the background and never throws into your code; use
  `TracerOptions.OnPublishError` to see failures. Set `OPENLAYER_DISABLE_PUBLISH=true` to turn it
  off. `Tracer.Configure(new TracerOptions { ... })` sets the API key, pipeline, base URL or client
  in code.
- The chat client middleware needs the provider's `Microsoft.Extensions.AI` adapter, for example
  the `Microsoft.Extensions.AI.OpenAI` package for `AsIChatClient()`.

## Configuration

| Option (`OpenlayerClientOptions`) | Environment variable | Default |
|---|---|---|
| `ApiKey` | `OPENLAYER_API_KEY` | — (required) |
| `BaseUrl` | `OPENLAYER_BASE_URL` | `https://api.openlayer.com/v1` |
| `Timeout` | | 60 seconds |
| `HttpClient` | | Kiota's default handler chain: retries with backoff on 429/503/504, redirects, compression |

```csharp
var client = new OpenlayerClient(new OpenlayerClientOptions
{
    ApiKey = "...",
    BaseUrl = "https://openlayer.example.com/v1", // on-prem
    Timeout = TimeSpan.FromSeconds(30),
});
```

## Debugging

If no data reaches Openlayer, set `OPENLAYER_LOG=debug` (the same variable as the Python and
TypeScript SDKs) and run the app again. The SDK then writes what it does to stderr:

```text
[openlayer] tracer config: SDK 0.2.1, pipeline 182bd5e5-... (from OPENLAYER_INFERENCE_PIPELINE_ID), API key ...1234, base URL https://api.openlayer.com/v1, publish enabled
[openlayer] trace started: root step 'answer' (UserCall)
[openlayer] trace completed: 'answer', inferenceId 0e29d073-..., latency 10.0 ms, columns [inferenceTimestamp, inferenceId, output, latency, cost, tokens, steps, question]
[openlayer] publishing trace 0e29d073-... to pipeline 182bd5e5-...
[openlayer] HTTP POST https://api.openlayer.com/v1/inference-pipelines/182bd5e5-.../data-stream -> 401 Unauthorized (19 ms, request body 955 bytes): {"error":"Invalid API key","code":401}
[openlayer] could not publish trace 0e29d073-... to pipeline 182bd5e5-... after 58 ms. HTTP 401. ...
```

| Message | Cause |
|---|---|
| No `[openlayer]` lines | The variable did not reach the process, or no code runs in a traced step. |
| `trace started` but no `trace completed` | The root step was not disposed. |
| `not published: no inference pipeline id` | Set `OPENLAYER_INFERENCE_PIPELINE_ID`. |
| `cannot create a client` | `OPENLAYER_API_KEY` is missing. |
| `HTTP ... -> 401` / `404` | The API key is wrong, or the pipeline does not exist in its workspace. |
| `HTTP ... failed after ... ms` | Network error: DNS, proxy, firewall or timeout. |
| `the process is exiting while N trace(s) are still being sent` | Call `await Tracer.FlushAsync()` before exit. |

The API key is masked and row values are not logged. To send the messages to your own logger,
or to turn debug output on in code:

```csharp
Tracer.Configure(new TracerOptions
{
    Debug = true,
    Logger = message => logger.LogInformation("{Message}", message), // default: stderr
});
```

`OpenlayerClientOptions` has the same `Debug` and `Logger` options for direct API calls. HTTP
requests are not logged when you pass your own `HttpClient`.

## Errors

Non-2xx responses throw `Microsoft.Kiota.Abstractions.ApiException`; `ResponseStatusCode` holds the HTTP status. A missing API key throws `Openlayer.OpenlayerException`.

## How this SDK is built

The API layer under [`src/Openlayer/Generated`](src/Openlayer/Generated) is generated by [Kiota](https://github.com/microsoft/kiota) from the Openlayer OpenAPI spec. **Do not edit it by hand** — every spec change overwrites the whole folder. Everything else (the `OpenlayerClient` wrapper, tests, examples) is hand-written.

```sh
scripts/generate path/to/openapi.yaml   # regenerate (CI does this on every spec change)
dotnet test tests/Openlayer.Tests       # unit tests
scripts/parity                          # same requests as the Python SDK, byte for byte
scripts/parity --live                   # same results as the Python SDK against a real backend
```

## Requirements

.NET 8+ or any `netstandard2.0` runtime. Building needs the .NET 10 SDK (Kiota runs on it).

## License

Apache-2.0
