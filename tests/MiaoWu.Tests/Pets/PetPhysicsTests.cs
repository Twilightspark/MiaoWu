using System;
using MiaoWu.Core.Pets;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 抛掷物理：重力、撞边反弹、地面摩擦与停稳，以及松手速度的取法。
    /// 这些都是「用户甩一下」能看见的行为，参数按 [13 §4.5] 的规格固定。
    /// </summary>
    public sealed class PetPhysicsTests
    {
        private const double WorkLeft = 0.0;
        private const double WorkTop = 0.0;
        private const double WorkRight = 1920.0;
        private const double WorkBottom = 1040.0;
        private const double HalfWidth = 90.0;
        private const double BodyHeight = 260.0;

        private static readonly DateTime Start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void ThrownPetFallsUnderGravity()
        {
            PetThrowSimulation flight = Launch(800, 500, 0, 0);
            double startTop = flight.AnchorTop;

            flight.Step(1.0 / 30.0);

            Assert.True(flight.AnchorTop > startTop);
            Assert.True(flight.VelocityY > 0);
        }

        [Fact]
        public void HorizontalThrowSlidesAlongTheFloor()
        {
            PetThrowSimulation flight = Launch(400, WorkBottom, 900, 0);

            flight.Step(0.1);

            Assert.True(flight.AnchorLeft > 400);
            Assert.False(flight.IsAtRest);
        }

        [Fact]
        public void BounceReportsTheImpactSpeedAndLiftsThePet()
        {
            PetThrowSimulation flight = Launch(900, WorkBottom - 40, 0, 900);

            PetThrowStep step = default(PetThrowStep);
            for (int i = 0; i < 30 && !step.Bounced; i++)
            {
                step = flight.Step(1.0 / 60.0);
            }

            Assert.True(step.Bounced);
            Assert.Equal(PetImpactSurface.Floor, step.Surface);
            Assert.True(step.ImpactSpeed > 220.0);
            Assert.True(flight.VelocityY < 0);
        }

        [Fact]
        public void WallBounceReversesHorizontalVelocity()
        {
            PetThrowSimulation flight = Launch(WorkRight - 120, 700, 1200, 0);

            PetThrowStep step = default(PetThrowStep);
            for (int i = 0; i < 30 && !step.Bounced; i++)
            {
                step = flight.Step(1.0 / 60.0);
            }

            Assert.True(step.Bounced);
            Assert.Equal(PetImpactSurface.Wall, step.Surface);
            Assert.True(flight.VelocityX < 0);
            Assert.True(flight.AnchorLeft >= WorkRight - 120 - 1.0);
            Assert.True(flight.AnchorLeft <= WorkRight - HalfWidth + 1.0);
        }

        [Fact]
        public void CeilingKeepsTheFlyingPetInsideTheWorkArea()
        {
            PetThrowSimulation flight = Launch(900, 500, 0, -1500);

            for (int i = 0; i < 60; i++)
            {
                flight.Step(1.0 / 60.0);
                Assert.True(flight.AnchorTop - BodyHeight >= WorkTop - 0.001);
            }
        }

        [Fact]
        public void LongFrameDoesNotTunnelThroughTheFloor()
        {
            PetThrowSimulation flight = Launch(900, 1000, 0, 1800);

            // 卡顿 5 秒：补算上限之内也不许穿到地板下面。
            flight.Step(5.0);

            Assert.InRange(flight.AnchorTop, WorkTop, WorkBottom);
        }

        [Fact]
        public void ThrowSettlesOnTheFloorAndStops()
        {
            PetThrowSimulation flight = Launch(400, 500, 1600, -1200);

            for (int i = 0; i < 900 && !flight.IsAtRest; i++)
            {
                flight.Step(1.0 / 60.0);
            }

            Assert.True(flight.IsAtRest);
            Assert.Equal(WorkBottom, flight.AnchorTop, 1);
            Assert.InRange(flight.AnchorLeft, HalfWidth, WorkRight - HalfWidth);
            Assert.Equal(0.0, flight.VelocityX);
            Assert.Equal(0.0, flight.VelocityY);
        }

        [Fact]
        public void RestingSimulationIgnoresFurtherSteps()
        {
            PetThrowSimulation flight = Launch(400, WorkBottom, 0, 0);
            flight.Step(1.0 / 60.0);
            Assert.True(flight.IsAtRest);

            PetThrowStep step = flight.Step(1.0);

            Assert.False(step.Bounced);
            Assert.Equal(WorkBottom, flight.AnchorTop, 1);
        }

        [Fact]
        public void InitialVelocityIsClampedToTheConfiguredMaximum()
        {
            PetThrowSimulation flight = Launch(400, 400, 4000, -3000);

            double speed = Math.Sqrt(
                flight.VelocityX * flight.VelocityX + flight.VelocityY * flight.VelocityY);

            Assert.Equal(PetPhysicsOptions.Default.MaxThrowSpeed, speed, 0);
        }

        [Fact]
        public void PetWiderThanTheWorkAreaStartsCentered()
        {
            var flight = new PetThrowSimulation(
                PetPhysicsOptions.Default,
                0,
                0,
                100,
                800,
                120,
                260,
                0,
                400,
                800,
                0);

            Assert.Equal(50.0, flight.AnchorLeft, 0);
        }

        [Fact]
        public void ReleaseVelocityUsesTheLastHundredMilliseconds()
        {
            var tracker = new PetThrowVelocityTracker();
            tracker.Add(0, 0, Start);
            tracker.Add(120, 0, Start.AddMilliseconds(100));
            tracker.Add(240, 0, Start.AddMilliseconds(200));

            double velocityX;
            double velocityY;
            Assert.True(tracker.TryGetVelocity(
                Start.AddMilliseconds(200),
                PetPhysicsOptions.Default.MaxThrowSpeed,
                out velocityX,
                out velocityY));

            Assert.Equal(1200.0, velocityX, 0);
            Assert.Equal(0.0, velocityY, 0);
        }

        [Fact]
        public void ReleaseVelocityIsClampedToTheMaximumSpeed()
        {
            var tracker = new PetThrowVelocityTracker();
            tracker.Add(0, 0, Start);
            tracker.Add(900, 0, Start.AddMilliseconds(100));

            double velocityX;
            double velocityY;
            Assert.True(tracker.TryGetVelocity(
                Start.AddMilliseconds(100),
                PetPhysicsOptions.Default.MaxThrowSpeed,
                out velocityX,
                out velocityY));

            Assert.Equal(PetPhysicsOptions.Default.MaxThrowSpeed, velocityX, 0);
        }

        [Fact]
        public void TrackerNeedsTwoSamplesAndMeasurableTime()
        {
            var tracker = new PetThrowVelocityTracker();
            double velocityX;
            double velocityY;

            Assert.False(tracker.TryGetVelocity(Start, 1800, out velocityX, out velocityY));

            tracker.Add(0, 0, Start);
            Assert.False(tracker.TryGetVelocity(Start, 1800, out velocityX, out velocityY));

            // 两次采样只差 3ms：GetCursorPos 的抖动不算甩动。
            tracker.Add(50, 0, Start.AddMilliseconds(3));
            Assert.False(tracker.TryGetVelocity(Start.AddMilliseconds(3), 1800, out velocityX, out velocityY));
        }

        [Fact]
        public void ResetForgetsThePreviousDrag()
        {
            var tracker = new PetThrowVelocityTracker();
            tracker.Add(0, 0, Start);
            tracker.Add(200, 0, Start.AddMilliseconds(100));

            tracker.Reset();

            double velocityX;
            double velocityY;
            Assert.Equal(0, tracker.SampleCount);
            Assert.False(tracker.TryGetVelocity(
                Start.AddMilliseconds(100),
                1800,
                out velocityX,
                out velocityY));
        }

        private static PetThrowSimulation Launch(double left, double top, double velocityX, double velocityY)
        {
            return new PetThrowSimulation(
                PetPhysicsOptions.Default,
                WorkLeft,
                WorkTop,
                WorkRight,
                WorkBottom,
                HalfWidth,
                BodyHeight,
                left,
                top,
                velocityX,
                velocityY);
        }
    }
}
