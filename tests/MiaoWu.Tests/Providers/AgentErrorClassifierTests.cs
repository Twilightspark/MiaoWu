using System;
using System.IO;
using System.Threading.Tasks;
using MiaoWu.Core.Errors;
using MiaoWu.Infrastructure.Providers;
using Xunit;

namespace MiaoWu.Tests.Providers
{
    /// <summary>
    /// 错误分类决定“能不能自动重试”：传输层抖动（IOException / WebException / 超时）
    /// 必须落成可重试的网络 / 超时错误，不能落到 Unknown + 不可重试把整轮判死。
    /// </summary>
    public sealed class AgentErrorClassifierTests
    {
        private readonly AgentErrorClassifier _classifier = new AgentErrorClassifier();

        [Theory]
        [InlineData("io")]
        [InlineData("web")]
        [InlineData("disposed")]
        public void TransportFailuresAreRetryableNetworkErrors(string kind)
        {
            Exception exception;
            switch (kind)
            {
                case "io":
                    exception = new IOException("The response ended prematurely.");
                    break;
                case "web":
                    exception = new System.Net.WebException("基础连接已经关闭：接收时发生错误。");
                    break;
                default:
                    exception = new ObjectDisposedException("stream");
                    break;
            }

            AgentError error = _classifier.Classify(exception);

            Assert.Equal(AgentErrorKind.Network, error.Kind);
            Assert.True(error.Retryable);
        }

        [Fact]
        public void UserCancellationStaysCancelledAndNotRetryable()
        {
            AgentError error = _classifier.Classify(new OperationCanceledException());

            Assert.Equal(AgentErrorKind.Cancelled, error.Kind);
            Assert.False(error.Retryable);
        }

        [Fact]
        public void ServerExhaustedErrorsAreRetryable()
        {
            AgentError error = AgentErrorClassifier.FromHttp(503, "{\"error\":{\"message\":\"busy\"}}", "req-1");

            Assert.Equal(AgentErrorKind.Server, error.Kind);
            Assert.True(error.Retryable);
            Assert.Equal(503, error.HttpStatus);
        }
    }
}
