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
        public void GravityAndRestitutionShapeTheFlight()
        {
            PetThrowSimulation falling = Launch(800, 500, 0, 0);
            double startTop = falling.AnchorTop;
            falling.Step(1.0 / 30.0);
            Assert.True(falling.AnchorTop > startTop);
            Assert.True(falling.VelocityY > 0);

            PetThrowSimulation sliding = Launch(400, WorkBottom, 900, 0);
            sliding.Step(0.1);
            Assert.True(sliding.AnchorLeft > 400);
            Assert.False(sliding.IsAtRest);

            int springy = CountBounces(PetThrowFeel.DefaultGravity, 0.95);
            int dead = CountBounces(PetThrowFeel.DefaultGravity, 0.55);
            Assert.True(springy > dead + 2, "springy=" + springy + " dead=" + dead);

            PetThrowSimulation light = LaunchWith(
                PetPhysicsOptions.ForThrow(0.6, 0.9), 800, 400, 0, 0);
            PetThrowSimulation heavy = LaunchWith(
                PetPhysicsOptions.ForThrow(1.0, 0.9), 800, 400, 0, 0);
            light.Step(0.2);
            heavy.Step(0.2);
            Assert.True(light.AnchorTop < heavy.AnchorTop);
        }

        [Fact]
        public void BouncesReportTheirSurfaceAndStayInsideTheWorkArea()
        {
            PetThrowSimulation floorFlight = Launch(900, WorkBottom - 40, 0, 900);
            PetThrowStep floorStep = default(PetThrowStep);
            for (int i = 0; i < 30 && !floorStep.Bounced; i++)
            {
                floorStep = floorFlight.Step(1.0 / 60.0);
            }

            Assert.True(floorStep.Bounced);
            Assert.Equal(PetImpactSurface.Floor, floorStep.Surface);
            Assert.True(floorStep.ImpactSpeed > 220.0);
            Assert.True(floorFlight.VelocityY < 0);

            PetThrowSimulation wallFlight = Launch(WorkRight - 120, 700, 1200, 0);
            PetThrowStep wallStep = default(PetThrowStep);
            for (int i = 0; i < 30 && !wallStep.Bounced; i++)
            {
                wallStep = wallFlight.Step(1.0 / 60.0);
            }

            Assert.True(wallStep.Bounced);
            Assert.Equal(PetImpactSurface.Wall, wallStep.Surface);
            Assert.True(wallFlight.VelocityX < 0);
            Assert.True(wallFlight.AnchorLeft >= WorkRight - 120 - 1.0);
            Assert.True(wallFlight.AnchorLeft <= WorkRight - HalfWidth + 1.0);

            PetThrowSimulation ceilingFlight = Launch(900, 500, 0, -1500);
            for (int i = 0; i < 60; i++)
            {
                ceilingFlight.Step(1.0 / 60.0);
                Assert.True(ceilingFlight.AnchorTop - BodyHeight >= WorkTop - 0.001);
            }

            PetThrowSimulation highFlight = Launch(900, 1000, 0, -2400);
            double highest = double.MaxValue;
            bool ceilingBounced = false;
            for (int i = 0; i < 240 && !highFlight.IsAtRest; i++)
            {
                PetThrowStep step = highFlight.Step(1.0 / 60.0);
                ceilingBounced |= step.Surface == PetImpactSurface.Ceiling;
                highest = Math.Min(highest, highFlight.AnchorTop - BodyHeight);
            }

            Assert.True(ceilingBounced);
            // 头顶正好停在工作区上沿：不能拿画布上方的透明留白提前反弹。
            Assert.Equal(WorkTop, highest, 1);

            PetThrowSimulation diagonal = LaunchWith(
                PetPhysicsOptions.Default, 900, 1000, 1600, -2400);
            bool hitFloor = false;
            bool hitCeiling = false;
            bool hitWall = false;
            for (int i = 0; i < 600 && !diagonal.IsAtRest; i++)
            {
                PetThrowStep step = diagonal.Step(1.0 / 60.0);
                if (!step.Bounced)
                {
                    continue;
                }

                hitFloor |= step.Surface == PetImpactSurface.Floor;
                hitCeiling |= step.Surface == PetImpactSurface.Ceiling;
                hitWall |= step.Surface == PetImpactSurface.Wall;
            }

            Assert.True(hitFloor, "没有撞地面");
            Assert.True(hitCeiling, "没有撞天花板");
            Assert.True(hitWall, "没有撞左右墙");
        }

        [Fact]
        public void LongFrameSettlesOnTheFloorAndThenIgnoresSteps()
        {
            PetThrowSimulation stabbed = Launch(900, 1000, 0, 1800);
            // 卡顿 5 秒：补算上限之内也不许穿到地板下面。
            stabbed.Step(5.0);
            Assert.InRange(stabbed.AnchorTop, WorkTop, WorkBottom);

            PetThrowSimulation settling = Launch(400, 500, 1600, -1200);
            for (int i = 0; i < 900 && !settling.IsAtRest; i++)
            {
                settling.Step(1.0 / 60.0);
            }

            Assert.True(settling.IsAtRest);
            Assert.Equal(WorkBottom, settling.AnchorTop, 1);
            Assert.InRange(settling.AnchorLeft, HalfWidth, WorkRight - HalfWidth);
            Assert.Equal(0.0, settling.VelocityX);
            Assert.Equal(0.0, settling.VelocityY);

            PetThrowSimulation resting = Launch(400, WorkBottom, 0, 0);
            resting.Step(1.0 / 60.0);
            Assert.True(resting.IsAtRest);
            PetThrowStep step = resting.Step(1.0);
            Assert.False(step.Bounced);
            Assert.Equal(WorkBottom, resting.AnchorTop, 1);
        }

        [Fact]
        public void NarrowWorkAreaKeepsThePetInside()
        {
            var widerThanArea = new PetThrowSimulation(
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
            Assert.Equal(50.0, widerThanArea.AnchorLeft, 0);

            // 工作区（100 宽）比猫（半宽 90）还窄：没有横墙可弹，但也不能飞出工作区。
            var flight = new PetThrowSimulation(
                PetPhysicsOptions.Default,
                0, 0, 100, 400,
                HalfWidth, BodyHeight,
                50, 400,
                3000, 0);
            for (int i = 0; i < 120; i++)
            {
                flight.Step(1.0 / 60.0);
            }

            Assert.InRange(flight.AnchorLeft, 0.0, 100.0);
        }

        [Fact]
        public void InitialVelocityIsClampedToTheConfiguredMaximum()
        {
            PetThrowSimulation flight = Launch(400, 400, 4000, -3000);

            double speed = Math.Sqrt(
                flight.VelocityX * flight.VelocityX + flight.VelocityY * flight.VelocityY);

            Assert.Equal(PetPhysicsOptions.Default.MaxThrowSpeed, speed, 0);
        }

        [Theory]
        [InlineData(0.6, 1200.0)]
        [InlineData(0.9, 1800.0)]
        [InlineData(1.0, 2000.0)]
        public void NormalizedGravityMapsToAcceleration(double normalized, double expected)
        {
            Assert.Equal(expected, PetThrowFeel.GravityToAcceleration(normalized), 3);
            Assert.Equal(expected, PetPhysicsOptions.ForThrow(normalized, 0.9).Gravity, 3);
        }

        [Fact]
        public void DefaultPhysicsUsesTheDefaultThrowFeel()
        {
            // 默认重力 0.9（1800 DIP/s²），弹性 0.90（原「小」档手感）。
            Assert.Equal(PetThrowFeel.MaxGravity * PetThrowFeel.DefaultGravity, PetPhysicsOptions.Default.Gravity, 3);
            Assert.Equal(PetThrowFeel.DefaultRestitution, PetPhysicsOptions.Default.Restitution, 3);
        }

        [Theory]
        [InlineData(null, PetThrowFeel.DefaultGravity)]
        [InlineData("light", 0.6)]
        [InlineData("heavy", 1.0)]
        [InlineData("bogus", PetThrowFeel.DefaultGravity)]
        public void LegacyGravityTextFallsBackToNormalizedValues(string text, double expected)
        {
            Assert.Equal(expected, PetThrowFeel.FromLegacyGravity(text), 3);
            Assert.Equal(
                expected,
                PetThrowFeel.NormalizeGravity(PetThrowFeel.FromLegacyGravity(text)),
                3);
        }

        [Theory]
        [InlineData(-0.5, 0.0)]
        [InlineData(0.35, 0.35)]
        [InlineData(1.4, 1.0)]
        [InlineData(double.NaN, PetThrowFeel.DefaultGravity)]
        public void GravityAndRestitutionAreClamped(double value, double expected)
        {
            Assert.Equal(expected, PetThrowFeel.NormalizeGravity(value), 3);
            Assert.Equal(expected, PetThrowFeel.NormalizeRestitution(value), 3);
        }

        [Fact]
        public void TrackerMeasuresAndClampsReleaseVelocity()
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

            var fast = new PetThrowVelocityTracker();
            fast.Add(0, 0, Start);
            fast.Add(900, 0, Start.AddMilliseconds(100));
            Assert.True(fast.TryGetVelocity(
                Start.AddMilliseconds(100),
                PetPhysicsOptions.Default.MaxThrowSpeed,
                out velocityX,
                out velocityY));
            Assert.Equal(PetPhysicsOptions.Default.MaxThrowSpeed, velocityX, 0);
        }

        [Fact]
        public void TrackerRejectsIncompleteStaleOrResetSamples()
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

            var stale = new PetThrowVelocityTracker();
            stale.Add(0, 0, Start);
            stale.Add(400, 0, Start.AddMilliseconds(100));
            // 拖完停住 480ms 再松手：采样点已经过期，不能拿旧的位移把猫甩出去。
            Assert.False(stale.TryGetVelocity(
                Start.AddMilliseconds(580),
                PetPhysicsOptions.Default.MaxThrowSpeed,
                out velocityX,
                out velocityY));

            stale.Reset();
            Assert.Equal(0, stale.SampleCount);
            Assert.False(stale.TryGetVelocity(
                Start.AddMilliseconds(580),
                1800,
                out velocityX,
                out velocityY));
        }

        private static PetThrowSimulation Launch(double left, double top, double velocityX, double velocityY)
        {
            return LaunchWith(PetPhysicsOptions.Default, left, top, velocityX, velocityY);
        }

        /// <summary>同一条斜抛轨迹在指定重力 / 弹性下弹了多少次（含地面 / 天花板 / 左右墙）。</summary>
        private static int CountBounces(double gravity, double restitution)
        {
            PetThrowSimulation flight = LaunchWith(
                PetPhysicsOptions.ForThrow(gravity, restitution), 900, 1000, 1500, -2000);
            int count = 0;
            for (int i = 0; i < 1200 && !flight.IsAtRest; i++)
            {
                PetThrowStep step = flight.Step(1.0 / 60.0);
                if (step.Bounced)
                {
                    count++;
                }
            }

            return count;
        }

        private static PetThrowSimulation LaunchWith(
            PetPhysicsOptions options,
            double left,
            double top,
            double velocityX,
            double velocityY)
        {
            return new PetThrowSimulation(
                options,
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
