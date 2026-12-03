using System;
using System.Collections.Generic;
using MiaoWu.Core.Pets;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 桌宠状态机：只吃「现在几点 + 发生了什么」，所以每个分支都能定时定点断言。
    /// 这里固定的是「什么时候睡、怎么醒、点击能不能打断」这几条用户看得见的行为。
    /// </summary>
    public sealed class PetBehaviorTests
    {
        private static readonly DateTime Start = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void SleepsOnlyAfterConfiguredIdleTime()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Wake);

            behavior.Tick(Start.AddMinutes(4));
            Assert.Equal(PetState.Idle, behavior.State);

            behavior.Tick(Start.AddMinutes(5));
            Assert.Equal(PetState.Sleeping, behavior.State);
        }

        [Fact]
        public void WithoutSleepClipNeverSleeps()
        {
            PetBehavior behavior = Create(PetSlots.Idle);

            behavior.Tick(Start.AddHours(6));

            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void ZeroSleepAfterDisablesSleep()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep);
            behavior.SleepAfter = TimeSpan.Zero;

            behavior.Tick(Start.AddHours(2));

            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void ActivityWakesSleepingPetThroughWakeClip()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Wake);
            behavior.Tick(Start.AddMinutes(5));

            behavior.NotifyActivity(Start.AddMinutes(6));

            Assert.Equal(PetState.Waking, behavior.State);
        }

        [Fact]
        public void ActivityWithoutWakeClipGoesStraightToIdle()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep);
            behavior.Tick(Start.AddMinutes(5));

            behavior.NotifyActivity(Start.AddMinutes(6));

            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void WakingWaitsForClipCompletionAndIgnoresMoreActivity()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Wake);
            behavior.Tick(Start.AddMinutes(5));
            behavior.NotifyActivity(Start.AddMinutes(6));

            behavior.NotifyActivity(Start.AddMinutes(6).AddSeconds(1));
            Assert.Equal(PetState.Waking, behavior.State);

            behavior.NotifyClipCompleted(Start.AddMinutes(6).AddSeconds(2));
            Assert.Equal(PetState.Idle, behavior.State);

            // 醒完立刻再 tick 一次不能马上又睡着：活动时间已经刷新过。
            behavior.Tick(Start.AddMinutes(6).AddSeconds(3));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void ClickWhileSleepingWakesAndDoesNotHop()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Wake);
            behavior.Tick(Start.AddMinutes(5));

            int hops = 0;
            behavior.HopRequested += (sender, args) => hops++;

            behavior.NotifyClick(Start.AddMinutes(6));

            Assert.Equal(PetState.Waking, behavior.State);
            Assert.Equal(0, hops);
        }

        [Fact]
        public void ClickPlaysReactionClipWhenAvailable()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.React);

            int hops = 0;
            behavior.HopRequested += (sender, args) => hops++;

            behavior.NotifyClick(Start.AddMinutes(1));

            Assert.Equal(PetState.Reacting, behavior.State);
            Assert.Equal(0, hops);

            behavior.NotifyClick(Start.AddMinutes(1).AddSeconds(1));
            Assert.Equal(PetState.Reacting, behavior.State);

            behavior.NotifyClipCompleted(Start.AddMinutes(1).AddSeconds(2));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void ClickWithoutReactionClipAsksForHop()
        {
            PetBehavior behavior = Create(PetSlots.Idle);

            int hops = 0;
            behavior.HopRequested += (sender, args) => hops++;

            behavior.NotifyClick(Start.AddMinutes(1));
            behavior.NotifyClick(Start.AddMinutes(2));

            Assert.Equal(PetState.Idle, behavior.State);
            Assert.Equal(2, hops);
        }

        [Fact]
        public void DraggingSuspendsSleepAndRestartsIdleWhenReleased()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep);
            behavior.BeginDrag(Start.AddMinutes(4));

            behavior.Tick(Start.AddMinutes(30));
            Assert.Equal(PetState.Dragging, behavior.State);

            behavior.EndDrag(Start.AddMinutes(30));
            Assert.Equal(PetState.Idle, behavior.State);

            behavior.Tick(Start.AddMinutes(31));
            Assert.Equal(PetState.Idle, behavior.State);

            behavior.Tick(Start.AddMinutes(35));
            Assert.Equal(PetState.Sleeping, behavior.State);
        }

        [Fact]
        public void StateChangedFiresOnlyWhenStateActuallyChanges()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Wake);

            var changes = new List<PetState>();
            behavior.StateChanged += (sender, args) => changes.Add(args.Current);

            behavior.Tick(Start.AddMinutes(1));
            behavior.NotifyActivity(Start.AddMinutes(2));
            behavior.Tick(Start.AddMinutes(3));
            behavior.Tick(Start.AddMinutes(9));
            behavior.NotifyActivity(Start.AddMinutes(10));
            behavior.NotifyClipCompleted(Start.AddMinutes(10).AddSeconds(1));

            Assert.Equal(
                new[] { PetState.Sleeping, PetState.Waking, PetState.Idle },
                changes);
        }

        [Fact]
        public void WorkStatesAreIgnoredWhenTheirClipsAreMissing()
        {
            PetBehavior behavior = Create(PetSlots.Idle);

            behavior.NotifyWork(PetWorkState.Thinking, Start.AddMinutes(1));
            Assert.Equal(PetState.Idle, behavior.State);

            behavior.NotifyWork(PetWorkState.Done, Start.AddMinutes(2));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void WorkStateFollowsThinkingThenWorking()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Think, PetSlots.Work);

            behavior.NotifyWork(PetWorkState.Thinking, Start.AddMinutes(1));
            Assert.Equal(PetState.Thinking, behavior.State);

            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1).AddSeconds(2));
            Assert.Equal(PetState.Working, behavior.State);

            behavior.NotifyWork(PetWorkState.None, Start.AddMinutes(1).AddSeconds(3));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Theory]
        [InlineData(PetWorkState.Done, PetState.Finished)]
        [InlineData(PetWorkState.Error, PetState.Failed)]
        public void OneShotWorkStateReturnsToIdleAfterClip(PetWorkState work, PetState expected)
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Done, PetSlots.Error);

            behavior.NotifyWork(work, Start.AddMinutes(1));
            Assert.Equal(expected, behavior.State);

            behavior.NotifyClipCompleted(Start.AddMinutes(1).AddSeconds(2));
            Assert.Equal(PetState.Idle, behavior.State);
            Assert.Equal(PetWorkState.None, behavior.WorkState);
        }

        [Fact]
        public void SleepingSilencesWorkStates()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Think);
            behavior.Tick(Start.AddMinutes(5));

            behavior.NotifyWork(PetWorkState.Thinking, Start.AddMinutes(6));
            Assert.Equal(PetState.Sleeping, behavior.State);

            // 醒来只回到空闲，不补播睡眠期间错过的「思考」。
            behavior.NotifyActivity(Start.AddMinutes(7));
            behavior.NotifyClipCompleted(Start.AddMinutes(7).AddSeconds(1));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void WorkingFallsBackToThinkingWhenWorkClipIsMissing()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Think);

            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1));

            // 只有 think 素材时，工具执行期间保持思考循环，不抖回 idle。
            Assert.Equal(PetState.Thinking, behavior.State);
        }

        [Fact]
        public void WorkingBlocksSleepUntilWorkClears()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.Work);
            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1));

            behavior.Tick(Start.AddMinutes(30));

            Assert.Equal(PetState.Working, behavior.State);
        }

        [Fact]
        public void ClickDuringWorkPlaysReactionThenRestoresWork()
        {
            PetBehavior behavior = Create(
                PetSlots.Idle, PetSlots.React, PetSlots.Think);

            behavior.NotifyWork(PetWorkState.Thinking, Start.AddMinutes(1));
            behavior.NotifyClick(Start.AddMinutes(1).AddSeconds(1));
            Assert.Equal(PetState.Reacting, behavior.State);

            behavior.NotifyClipCompleted(Start.AddMinutes(1).AddSeconds(3));
            Assert.Equal(PetState.Thinking, behavior.State);
        }

        [Fact]
        public void DraggingDuringWorkRestoresWorkOnRelease()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Work);

            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1));
            behavior.BeginDrag(Start.AddMinutes(1).AddSeconds(1));
            Assert.Equal(PetState.Dragging, behavior.State);

            behavior.EndDrag(Start.AddMinutes(1).AddSeconds(5));
            Assert.Equal(PetState.Working, behavior.State);
        }

        [Fact]
        public void ThrownPetLeavesTheDragPoseAndReturnsToWorkAfterLanding()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Work);

            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1));
            behavior.BeginDrag(Start.AddMinutes(1).AddSeconds(1));
            Assert.Equal(PetState.Dragging, behavior.State);

            behavior.BeginThrow(Start.AddMinutes(1).AddSeconds(2));
            Assert.Equal(PetState.Thrown, behavior.State);

            // 飞行中工作事件只更新档位，不打断待机（初始状态）姿势。
            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1).AddSeconds(3));
            Assert.Equal(PetState.Thrown, behavior.State);

            behavior.EndThrow(Start.AddMinutes(1).AddSeconds(4));
            Assert.Equal(PetState.Working, behavior.State);
        }

        [Fact]
        public void ThrownPetWithoutWorkReturnsToIdleAndDoesNotSleepInFlight()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep);

            behavior.BeginDrag(Start.AddMinutes(4));
            behavior.BeginThrow(Start.AddMinutes(4).AddSeconds(1));
            Assert.Equal(PetState.Thrown, behavior.State);

            behavior.Tick(Start.AddMinutes(30));
            Assert.Equal(PetState.Thrown, behavior.State);

            behavior.EndThrow(Start.AddMinutes(30));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        [Fact]
        public void TeasingPausesSleepAndClickReactions()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep, PetSlots.React);
            behavior.BeginTease(Start.AddMinutes(1));

            behavior.Tick(Start.AddMinutes(30));
            behavior.NotifyClick(Start.AddMinutes(30).AddSeconds(1));

            Assert.Equal(PetState.Teasing, behavior.State);
        }

        [Fact]
        public void TeasingDefersWorkStateUntilExit()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Think, PetSlots.Work);
            behavior.NotifyWork(PetWorkState.Working, Start.AddMinutes(1));
            behavior.BeginTease(Start.AddMinutes(1).AddSeconds(1));

            // 逗猫期间智能体可能已经换档：只记档位，不打断跑 / 扑抓。
            behavior.NotifyWork(PetWorkState.Thinking, Start.AddMinutes(1).AddSeconds(2));
            Assert.Equal(PetState.Teasing, behavior.State);

            behavior.EndTease(Start.AddMinutes(1).AddSeconds(3));
            Assert.Equal(PetState.Thinking, behavior.State);
        }

        [Fact]
        public void TeasingFromSleepGoesStraightToTeasingAndDoesNotNeedAWakeClip()
        {
            PetBehavior behavior = Create(PetSlots.Idle, PetSlots.Sleep);
            behavior.Tick(Start.AddMinutes(5));
            Assert.Equal(PetState.Sleeping, behavior.State);

            behavior.BeginTease(Start.AddMinutes(6));

            Assert.Equal(PetState.Teasing, behavior.State);
            behavior.EndTease(Start.AddMinutes(6).AddSeconds(1));
            Assert.Equal(PetState.Idle, behavior.State);
        }

        private static PetBehavior Create(params string[] slots)
        {
            var available = new HashSet<string>(slots, StringComparer.Ordinal);
            return new PetBehavior(slot => available.Contains(slot), Start)
            {
                SleepAfter = TimeSpan.FromMinutes(5)
            };
        }
    }
}
