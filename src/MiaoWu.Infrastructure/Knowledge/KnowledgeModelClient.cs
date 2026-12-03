using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Models;
using MiaoWu.Core.Text;

namespace MiaoWu.Infrastructure.Knowledge
{
    /// <summary>
    /// 编译器的模型接缝：用默认模型做一次非流式语义的补全，只取正文文本。
    /// 它不抛业务异常，任何失败都折成 <see cref="KnowledgeModelResponse"/>；
    /// 超时固定 120 秒（与 docs/06 §6.8 的「单来源 &lt; 2 min」一致）。
    /// </summary>
    public sealed class KnowledgeModelClient : IKnowledgeModelClient
    {
        /// <summary>单次编译调用的输出上限；再大也没有意义，抽取结果就是一段 JSON。</summary>
        public const int MaxOutputTokens = 4096;

        /// <summary>单次调用超时。</summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

        /// <summary>编译调用的稳定会话 id，用于 Provider 侧的 prompt cache。</summary>
        public const string SessionId = "knowledge-compile";

        private const double Temperature = 0.2;

        private readonly Func<IModelRegistry> _registry;
        private readonly Action<string, string> _log;

        /// <summary>延迟解析模型注册表：设置页换模型后下一次编译立刻生效。</summary>
        public KnowledgeModelClient(Func<IModelRegistry> registry, Action<string, string> log = null)
        {
            _registry = registry;
            _log = log;
        }

        /// <summary>直接持有注册表的简便构造（注册表只读快照语义由实现保证）。</summary>
        public KnowledgeModelClient(IModelRegistry registry, Action<string, string> log = null)
            : this(registry == null ? (Func<IModelRegistry>)null : () => registry, log)
        {
        }

        public async Task<KnowledgeModelResponse> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken)
        {
            IModelRegistry registry = null;
            try
            {
                registry = _registry == null ? null : _registry();
            }
            catch (Exception exception)
            {
                return Failure("knowledge_model_unavailable", "读取模型注册表失败：" + exception.Message);
            }

            if (registry == null)
            {
                return Failure("knowledge_model_unavailable", "还没有可用的模型，无法编译。");
            }

            ModelDescriptor model = null;
            IModelApi api = null;
            try
            {
                model = registry.GetDefault();
                if (model == null)
                {
                    return Failure("knowledge_model_unavailable", "还没有选择默认模型，无法编译。");
                }

                api = registry.GetApi(model.Api);
                if (api == null)
                {
                    return Failure(
                        "knowledge_model_unavailable",
                        "模型 " + model.GetDisplayName() + " 的协议实现不可用（" + (model.Api ?? "未知") + "）。");
                }
            }
            catch (Exception exception)
            {
                return Failure("knowledge_model_unavailable", "解析模型失败：" + exception.Message);
            }

            var builder = new StringBuilder();
            LlmResponse completed = null;
            TokenUsage usage = null;
            int maxOutput = model.MaxOutputTokens > 0
                ? Math.Min(model.MaxOutputTokens, MaxOutputTokens)
                : MaxOutputTokens;

            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(Timeout);
                    CancellationToken token = timeout.Token;

                    ProviderCredential credential = await registry
                        .ResolveCredentialAsync(model.ProviderId, token)
                        .ConfigureAwait(false);

                    var request = new LlmRequest
                    {
                        SystemPrompt = systemPrompt ?? string.Empty,
                        Temperature = Temperature,
                        MaxOutputTokens = maxOutput,
                        SessionId = SessionId
                    };

                    var message = new LlmMessage { Role = "user" };
                    message.Content.Add(new LlmContent { Type = "text", Text = userPrompt ?? string.Empty });
                    request.Messages.Add(message);

                    using (ILlmStream stream = api.Open(model, request, credential, token))
                    {
                        if (stream == null)
                        {
                            return Failure("knowledge_model_error", "模型协议没有返回可读的流。");
                        }

                        while (true)
                        {
                            LlmStreamEvent streamEvent = await stream
                                .ReadAsync(token)
                                .ConfigureAwait(false);
                            if (streamEvent == null)
                            {
                                break;
                            }

                            var delta = streamEvent as LlmTextDelta;
                            if (delta != null)
                            {
                                if (delta.Delta != null)
                                {
                                    builder.Append(delta.Delta);
                                }

                                continue;
                            }

                            var failed = streamEvent as LlmFailed;
                            if (failed != null)
                            {
                                AgentError error = failed.Error;
                                return Failure(
                                    ClassifyCode(error),
                                    "模型请求失败：" + (error == null || string.IsNullOrWhiteSpace(error.Message)
                                        ? "未知错误"
                                        : error.Message));
                            }

                            var finished = streamEvent as LlmCompleted;
                            if (finished != null)
                            {
                                completed = finished.Response;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Failure("knowledge_model_timeout", "编译模型调用超时（120 秒）。");
            }
            catch (OperationCanceledException)
            {
                return Failure("cancelled", "编译已取消。");
            }
            catch (Exception exception)
            {
                Log("调用失败：" + exception.Message);
                return Failure("knowledge_model_error", "编译模型调用失败：" + exception.Message);
            }

            if (builder.Length == 0 && completed != null && completed.Content != null)
            {
                foreach (LlmContent content in completed.Content)
                {
                    if (content != null
                        && string.Equals(content.Type, "text", StringComparison.Ordinal)
                        && content.Text != null)
                    {
                        builder.Append(content.Text);
                    }
                }
            }

            if (completed != null && completed.Usage != null)
            {
                usage = completed.Usage;
            }

            string text = builder.ToString();
            return new KnowledgeModelResponse
            {
                Success = true,
                Text = text,
                TokensIn = usage != null && usage.Input > 0
                    ? usage.Input
                    : TokenEstimator.Estimate(systemPrompt) + TokenEstimator.Estimate(userPrompt),
                TokensOut = usage != null && usage.Output > 0
                    ? usage.Output
                    : TokenEstimator.Estimate(text)
            };
        }

        private static string ClassifyCode(AgentError error)
        {
            if (error == null)
            {
                return "knowledge_model_error";
            }

            switch (error.Kind)
            {
                case AgentErrorKind.Timeout:
                    return "knowledge_model_timeout";
                case AgentErrorKind.Auth:
                case AgentErrorKind.Permission:
                    return "knowledge_model_auth";
                case AgentErrorKind.RateLimited:
                    return "knowledge_model_rate_limited";
                case AgentErrorKind.Cancelled:
                    return "cancelled";
                default:
                    return "knowledge_model_error";
            }
        }

        private static KnowledgeModelResponse Failure(string code, string message)
        {
            return new KnowledgeModelResponse
            {
                Success = false,
                ErrorCode = code ?? "knowledge_model_error",
                ErrorMessage = message ?? "模型调用失败。"
            };
        }

        private void Log(string message)
        {
            if (_log != null)
            {
                _log("knowledge.compile", message);
            }
        }
    }
}
