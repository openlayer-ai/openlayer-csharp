using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace Openlayer.Tracing
{
    /// <summary>
    /// An <see cref="IChatClient"/> middleware that records each call as a chat completion step:
    /// the messages, the response, the model, the token counts and the model parameters. Inside a
    /// trace the step nests under the active step; outside a trace each call is its own trace.
    /// <code>
    /// IChatClient chat = new OpenAI.Chat.ChatClient("gpt-4o", apiKey).AsIChatClient().WithOpenlayerTracing();
    /// </code>
    /// </summary>
    public sealed class OpenlayerChatClient : DelegatingChatClient
    {
        private readonly string? _provider;
        private readonly string? _defaultModel;

        /// <summary>Wrap <paramref name="innerClient"/>.</summary>
        public OpenlayerChatClient(IChatClient innerClient)
            : base(innerClient)
        {
            var metadata = innerClient.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
            _provider = ProviderDisplayName(metadata?.ProviderName);
            _defaultModel = metadata?.DefaultModelId;
        }

        /// <inheritdoc />
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages as IList<ChatMessage> ?? messages.ToList();
            var step = StartStep(list, options);
            try
            {
                var response = await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
                Record(step, response);
                return response;
            }
            catch (Exception ex)
            {
                step.Metadata["Exceptions"] = Tracer.ErrorText(ex);
                throw;
            }
            finally
            {
                step.End();
            }
        }

        /// <inheritdoc />
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages as IList<ChatMessage> ?? messages.ToList();
            var step = StartStep(list, options);
            var updates = new List<ChatResponseUpdate>();
            var stopwatch = Stopwatch.StartNew();
            double? firstTokenMs = null;
            try
            {
                await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken).ConfigureAwait(false))
                {
                    if (firstTokenMs == null && !string.IsNullOrEmpty(update.Text))
                    {
                        firstTokenMs = stopwatch.Elapsed.TotalMilliseconds;
                    }

                    updates.Add(update);
                    yield return update;
                }

                Record(step, updates.ToChatResponse());
                if (firstTokenMs.HasValue)
                {
                    step.Metadata["timeToFirstToken"] = firstTokenMs.Value;
                }
            }
            finally
            {
                // Also runs when the caller stops enumerating early or the call throws.
                if (step.Output == null && updates.Count > 0)
                {
                    step.Output = string.Concat(updates.Select(u => u.Text));
                }

                step.End();
            }
        }

        private ChatCompletionStep StartStep(IList<ChatMessage> messages, ChatOptions? options)
        {
            var name = (_provider ?? "LLM") + " Chat Completion";
            var inputs = new Dictionary<string, object?>
            {
                ["prompt"] = messages.Select(m => new Dictionary<string, object?>
                {
                    ["role"] = m.Role.Value,
                    ["content"] = m.Text,
                }).ToList(),
            };

            var step = (ChatCompletionStep)Tracer.CreateStep(name, StepType.ChatCompletion, inputs, null, null);
            step.Provider = _provider;
            step.Model = options?.ModelId ?? _defaultModel;
            step.ModelParameters = ModelParameters(options);
            return step;
        }

        private static void Record(ChatCompletionStep step, ChatResponse response)
        {
            step.Model = response.ModelId ?? step.Model;
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            step.Output = string.IsNullOrEmpty(response.Text) && calls.Count > 0
                ? calls.Select(c => new Dictionary<string, object?> { ["name"] = c.Name, ["arguments"] = c.Arguments }).ToList()
                : (object)response.Text;

            var usage = response.Usage;
            if (usage != null)
            {
                step.PromptTokens = usage.InputTokenCount;
                step.CompletionTokens = usage.OutputTokenCount;
                step.Tokens = usage.TotalTokenCount
                    ?? (usage.InputTokenCount.HasValue || usage.OutputTokenCount.HasValue
                        ? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0)
                        : (long?)null);
            }

            if (response.FinishReason.HasValue)
            {
                step.Metadata["finishReason"] = response.FinishReason.Value.Value;
            }
        }

        private static IDictionary<string, object?> ModelParameters(ChatOptions? options)
        {
            var parameters = new Dictionary<string, object?>();
            if (options == null)
            {
                return parameters;
            }

            void Add(string key, object? value)
            {
                if (value != null) parameters[key] = value;
            }

            Add("temperature", options.Temperature);
            Add("max_tokens", options.MaxOutputTokens);
            Add("top_p", options.TopP);
            Add("top_k", options.TopK);
            Add("frequency_penalty", options.FrequencyPenalty);
            Add("presence_penalty", options.PresencePenalty);
            Add("seed", options.Seed);
            if (options.StopSequences != null && options.StopSequences.Count > 0)
            {
                parameters["stop"] = options.StopSequences.ToList();
            }

            if (options.Tools != null && options.Tools.Count > 0)
            {
                parameters["tools"] = options.Tools.Select(t => t.Name).ToList();
            }

            return parameters;
        }

        /// <summary>Map M.E.AI provider names to the names the Python SDK uses.</summary>
        internal static string? ProviderDisplayName(string? providerName)
        {
            if (string.IsNullOrEmpty(providerName))
            {
                return null;
            }

            switch (providerName!.ToLowerInvariant())
            {
                case "openai": return "OpenAI";
                case "azure.ai.openai":
                case "azure_openai":
                case "azureopenai": return "Azure";
                case "anthropic": return "Anthropic";
                case "ollama": return "Ollama";
                case "gcp.gemini":
                case "gemini": return "Google";
                case "aws.bedrock": return "Bedrock";
                case "mistral_ai": return "Mistral";
                default: return providerName;
            }
        }
    }

    /// <summary>Extension methods for tracing <see cref="IChatClient"/> calls.</summary>
    public static class OpenlayerChatClientExtensions
    {
        /// <summary>Record every call of this client in Openlayer traces.</summary>
        public static IChatClient WithOpenlayerTracing(this IChatClient client)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            return client as OpenlayerChatClient ?? new OpenlayerChatClient(client);
        }
    }
}
