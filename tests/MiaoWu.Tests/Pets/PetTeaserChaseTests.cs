using System;
using MiaoWu.Core.Pets;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 逗猫模式的追逐：只吃「逗猫棒在哪、晃得多快、过了多久」，所以每条手感都能定点断言。
    /// 这里固定的是「静止不追、晃动才追、停在旁边、只在本屏横移」四条。
    /// </summary>
    public sealed class PetTeaserChaseTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void StillWandDoesNotStartTheChase()
        {
            var chase = new PetTeaserChase(0, 2000, 90);
            chase.Begin(Start, 100);

            bool moved = chase.Update(Start.AddSeconds(1), 900, 0, 0.05);

            Assert.False(moved);
            Assert.Equal(100, chase.AnchorLeft, 3);
            Assert.Equal(PetTeaserPhase.Idle, chase.Phase);
        }

        [Fact]
        public void MovingWandPullsPetToOneBodyWidthBesideIt()
        {
            var chase = new PetTeaserChase(0, 2000, 90);
            chase.Begin(Start, 100);

            DateTime now = Start;
            for (int i = 0; i < 40; i++)
            {
                now = now.AddMilliseconds(50);
                chase.Update(now, 900, 500, 0.05);
            }

            Assert.InRange(chase.AnchorLeft, 900 - 108 - 2, 900 - 108 + 2);
            Assert.Equal(PetTeaserPhase.Pouncing, chase.Phase);
            Assert.Equal(1, chase.Facing);
        }

        [Fact]
        public void ChaseStopsShortlyAfterTheWandStops()
        {
            var chase = new PetTeaserChase(0, 2000, 90);
            chase.Begin(Start, 100);
            chase.Update(Start.AddMilliseconds(50), 900, 500, 0.05);

            double anchorWhileActive = chase.AnchorLeft;
            chase.Update(Start.AddMilliseconds(150), 900, 0, 0.05);

            Assert.NotEqual(anchorWhileActive, chase.AnchorLeft);
            Assert.NotEqual(PetTeaserPhase.Idle, chase.Phase);

            chase.Update(Start.AddSeconds(1), 900, 0, 0.05);
            Assert.Equal(PetTeaserPhase.Idle, chase.Phase);
        }

        [Fact]
        public void WandOnTheLeftFacesLeftAndStopsOnItsOtherSide()
        {
            var chase = new PetTeaserChase(0, 2000, 90);
            chase.Begin(Start, 1000);

            for (int i = 0; i < 40; i++)
            {
                chase.Update(Start.AddMilliseconds(50 * (i + 1)), 200, 500, 0.05);
            }

            Assert.InRange(chase.AnchorLeft, 200 + 108 - 2, 200 + 108 + 2);
            Assert.Equal(-1, chase.Facing);
            Assert.Equal(PetTeaserPhase.Pouncing, chase.Phase);
        }

        [Fact]
        public void PetStaysInsideItsOwnMonitor()
        {
            var chase = new PetTeaserChase(0, 500, 90);
            chase.Begin(Start, 100);

            for (int i = 0; i < 10; i++)
            {
                chase.Update(Start.AddMilliseconds(100 * (i + 1)), 3000, 800, 0.2);
            }

            Assert.Equal(500, chase.AnchorLeft, 3);
            Assert.Equal(PetTeaserPhase.Chasing, chase.Phase);
        }

        [Fact]
        public void BeginClampsTheStartingAnchorIntoTheWorkArea()
        {
            var chase = new PetTeaserChase(200, 600, 90);
            chase.Begin(Start, 50);

            Assert.Equal(200, chase.AnchorLeft, 3);
        }

        [Fact]
        public void WandCrossingThePetTurnsItAround()
        {
            var chase = new PetTeaserChase(0, 2000, 90);
            chase.Begin(Start, 1000);
            chase.Update(Start.AddMilliseconds(50), 1400, 500, 0.05);
            Assert.Equal(1, chase.Facing);

            chase.Update(Start.AddMilliseconds(100), 500, 500, 0.05);

            Assert.Equal(-1, chase.Facing);
        }
    }
}
