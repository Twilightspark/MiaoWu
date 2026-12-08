using System;
using System.Collections.Generic;
using MiaoWu.Core.Input;
using Xunit;

namespace MiaoWu.Tests.Input
{
    /// <summary>触发检测的边界用例：直接对应 docs/04 §11.7 与 docs/02 §8.7 的验收清单。</summary>
    public class TriggerDetectorTests
    {
        private static TriggerHit Detect(string draft, int? caret = null, TriggerGuardTier guard = TriggerGuardTier.Plain)
        {
            return TriggerDetector.Detect(draft, caret ?? draft.Length, guard);
        }

        [Fact]
        public void SlashTriggersAtLineStartOrAfterWhitespace()
        {
            TriggerHit leading = Detect("/pl");
            Assert.NotNull(leading);
            Assert.Equal(TriggerChar.Slash, leading.Trigger);
            Assert.Equal("pl", leading.Query);
            Assert.Equal(0, leading.Start);
            Assert.Equal(3, leading.End);
            Assert.True(leading.IsLeading);

            TriggerHit inline = Detect("先看一下 /comp");
            Assert.NotNull(inline);
            Assert.Equal("comp", inline.Query);
            Assert.False(inline.IsLeading);

            // 只有空白前缀才算 leading。
            Assert.True(Detect("   /p").IsLeading);
            Assert.False(Detect("x /p").IsLeading);
        }

        [Fact]
        public void SlashInProseUrlPathOrWithArgumentsDoesNotTrigger()
        {
            foreach (string draft in new[]
            {
                "https://a/b",
                "a/b",
                "see http:/x",
                "晚上好/明天见",
                "/plan args"
            })
            {
                Assert.Null(Detect(draft));
            }
        }

        [Fact]
        public void GuardTierSuppressesClaimsAndFreezesEverything()
        {
            Assert.Null(Detect("/pl", 3, TriggerGuardTier.Claimed));
            Assert.Null(Detect("@src/", 5, TriggerGuardTier.Frozen));
        }

        [Fact]
        public void AtTriggersWithQueryAndQuoting()
        {
            TriggerHit plain = Detect("@src/main.cs");
            Assert.NotNull(plain);
            Assert.Equal(TriggerChar.At, plain.Trigger);
            Assert.Equal("src/main.cs", plain.Query);
            Assert.False(plain.Quoted);
            Assert.True(plain.IsLeading);

            TriggerHit quoted = Detect("@\"a b");
            Assert.NotNull(quoted);
            Assert.True(quoted.Quoted);
            Assert.Equal("a b", quoted.Query);

            TriggerHit quotedInline = Detect("看一下 @\"dir/my file");
            Assert.NotNull(quotedInline);
            Assert.True(quotedInline.Quoted);
            Assert.Equal("dir/my file", quotedInline.Query);
            Assert.False(quotedInline.IsLeading);

            TriggerHit empty = Detect("hello @");
            Assert.NotNull(empty);
            Assert.Equal(string.Empty, empty.Query);
            Assert.Equal(6, empty.Start);
        }

        [Fact]
        public void AtInEmailBeforeSpaceOrAfterAClosedQuoteDoesNotTrigger()
        {
            Assert.Null(Detect("user@host"));
            Assert.Null(Detect("@ hello"));
            Assert.Null(Detect("@\"a b\" tail"));
        }

        [Fact]
        public void CaretInMiddleOnlySeesTextBeforeCaret()
        {
            TriggerHit hit = Detect("@a b", 2);

            Assert.NotNull(hit);
            Assert.Equal("a", hit.Query);
            Assert.Equal(2, hit.End);
        }

        [Fact]
        public void SignatureTracksQueryAndSpan()
        {
            TriggerHit first = Detect("@src/");
            TriggerHit second = Detect("@src/m");

            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.NotEqual(first.Signature, second.Signature);
        }
    }
}
