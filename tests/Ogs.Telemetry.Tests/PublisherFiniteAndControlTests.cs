using System.Net;
using System.Numerics;
using Ogs.Telemetry;
using Xunit;

namespace Ogs.Telemetry.Tests;

public class PublisherFiniteAndControlTests
{
    sealed class Wire : IDisposable
    {
        readonly TelemetryReceiver _receiver;
        readonly TelemetrySender _sender;
        readonly List<CapnpGen.MotionFrame.READER> _motion = new();
        readonly List<CapnpGen.EventFrame.READER> _events = new();
        CapnpGen.DiscoveryFrame.READER? _discovery;
        public readonly TelemetryPublisher Publisher;

        public Wire(int port)
        {
            _receiver = new TelemetryReceiver(group: TelemetryReceiver.LoopbackGroup, port: port, localInterface: IPAddress.Loopback);
            _receiver.DiscoveryReceived += d => { lock (_motion) _discovery = d; };
            _receiver.MotionReceived += m => { lock (_motion) _motion.Add(m); };
            _receiver.EventReceived += e => { lock (_motion) _events.Add(e); };
            _receiver.Start();
            _sender = new TelemetrySender(group: TelemetryReceiver.LoopbackGroup, port: port, localInterface: IPAddress.Loopback);
            Publisher = new TelemetryPublisher(_sender, "finite-test", motionHz: 60);
            Publisher.DeclareObject("car");
        }

        public CapnpGen.MotionObject.READER[] Motion(int count)
        {
            Assert.True(SpinWait.SpinUntil(() => { lock (_motion) return _motion.Count >= count; }, TimeSpan.FromSeconds(5)));
            lock (_motion) return _motion.Take(count).Select(m => m.Objects[0]).ToArray();
        }

        public CapnpGen.DiscoveryFrame.READER Discovery()
        {
            Assert.True(SpinWait.SpinUntil(() => { lock (_motion) return _discovery is not null; }, TimeSpan.FromSeconds(5)));
            lock (_motion) return _discovery!.Value;
        }

        public string[] EventNames()
        {
            SpinWait.SpinUntil(() => false, 100);
            lock (_motion) return _events.SelectMany(e => e.Events).Select(e => e.Name).Distinct().ToArray();
        }

        public void Dispose() { Publisher.Dispose(); _sender.Dispose(); _receiver.Dispose(); }
    }

    static float? Number(CapnpGen.MotionObject.READER o, ChannelHandle channel) =>
        o.Channels.Where(c => c.Id == channel.Id).Select(c => (float?)c.Number).SingleOrDefault();

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(1e300)]
    public void A_Channel_Without_A_Finite_Value_Is_Left_Out_Of_That_Frame(double bad)
    {
        using var wire = new Wire(41361);
        var rpm = wire.Publisher.DeclareChannel("engine.rpm", Unit.Rpm);
        var speed = wire.Publisher.DeclareChannel("body.speed", Unit.MetrePerSecond);
        double value = 900;
        wire.Publisher.BindChannelRaw(rpm, () => value);
        wire.Publisher.SetChannel(speed, 3);

        wire.Publisher.Tick(0.0);
        value = bad;
        wire.Publisher.Tick(0.017);
        value = 950;
        wire.Publisher.Tick(0.034);

        var frames = wire.Motion(3);
        Assert.Equal(new float?[] { 900, null, 950 }, frames.Select(f => Number(f, rpm)));
        Assert.Equal(new float?[] { 3, 3, 3 }, frames.Select(f => Number(f, speed)));
    }

    [Theory]
    [InlineData("haptics.stallBuffet.amplitude")]
    [InlineData("ffb.steering.torque")]
    public void A_Force_Or_Vibration_Without_A_Finite_Value_Is_Sent_As_Zero(string name)
    {
        using var wire = new Wire(41362);
        var channel = wire.Publisher.DeclareChannel(name, Unit.Scalar);
        wire.Publisher.SetChannel(channel, double.NaN);

        wire.Publisher.Tick(0.0);

        Assert.Equal(0f, Number(wire.Motion(1)[0], channel));
    }

    [Fact]
    public void A_Non_Finite_Pose_Holds_The_Last_Finite_One()
    {
        using var wire = new Wire(41363);
        var position = new Vector3(1, 2, 3);
        var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f);
        var good = orientation;
        wire.Publisher.BindPose(() => position, () => orientation);
        wire.Publisher.BindBodyDynamics(() => (new Vector3(position.X, 0, 0), Vector3.Zero));
        wire.Publisher.BindLocalGravity(() => new Vector3(0, position.Y, 0));

        wire.Publisher.Tick(0.0);
        position = new Vector3(float.NaN, float.PositiveInfinity, 3);
        orientation = new Quaternion(float.NaN, 0, 0, 1);
        wire.Publisher.Tick(0.017);

        var held = wire.Motion(2)[1];
        Assert.Equal((1f, 2f, 3f), (held.Position.X, held.Position.Y, held.Position.Z));
        Assert.Equal((good.Y, good.W), (held.Orientation.Y, held.Orientation.W));
        Assert.Equal(CapnpGen.MotionObject.WHICH.NoDynamics, held.which);
        Assert.Equal(CapnpGen.MotionObject.localGravity.WHICH.NoLocalGravity, held.LocalGravity.which);
    }

    [Fact]
    public void Non_Finite_Events_Environment_And_Ranges_Never_Reach_The_Wire()
    {
        using var wire = new Wire(41364);
        wire.Publisher.DeclareChannel("engine.rpm", Unit.Rpm, min: 0, max: double.PositiveInfinity);
        wire.Publisher.SetEnvironment(float.NaN, float.NaN, 20f, 101325f, Schema.ContactMedium.Asphalt);
        wire.Publisher.FireEvent("collision.impact", intensity: float.NaN);
        wire.Publisher.FireEvent("collision.scrape", 0.5f, float.PositiveInfinity, new Vector3(float.NaN, 0, 0));

        wire.Publisher.Tick(0.0);

        var discovery = wire.Discovery();
        Assert.Equal(BodyDynamicsDeriver.Gravity, discovery.Environment.Gravity);
        Assert.Equal(CapnpGen.Environment.atmosphere.WHICH.NoAtmosphere, discovery.Environment.Atmosphere.which);
        Assert.Equal(0, discovery.Objects[0].Channels[0].Range.Max);
        Assert.Equal(new[] { "collision.scrape" }, wire.EventNames());
    }

    [Fact]
    public void Losing_Control_Rides_Every_Frame_Without_Dynamics_And_Keeps_Events()
    {
        using var wire = new Wire(41365);
        wire.Publisher.DeclareInControl();
        wire.Publisher.BindBodyDynamics(() => (new Vector3(0, 9.80665f, 0), Vector3.Zero));

        wire.Publisher.Tick(0.0);
        wire.Publisher.FireEvent("collision.impact");
        wire.Publisher.SetInControl(false);
        wire.Publisher.Tick(0.1);
        wire.Publisher.SetInControl(true);
        wire.Publisher.Tick(0.2);

        var frames = wire.Motion(3);
        Assert.Equal(new[] { true, false, true }, frames.Select(f => f.Channels.Single().Boolean));
        Assert.Equal(new[]
        {
            CapnpGen.MotionObject.WHICH.BodyDynamics,
            CapnpGen.MotionObject.WHICH.NoDynamics,
            CapnpGen.MotionObject.WHICH.BodyDynamics,
        }, frames.Select(f => f.which));
        Assert.Equal(new[] { "collision.impact" }, wire.EventNames());
    }

    [Fact]
    public void SetInControl_After_The_First_Tick_Requires_DeclareInControl()
    {
        using var wire = new Wire(41366);
        wire.Publisher.Tick(0.0);
        Assert.Throws<InvalidOperationException>(() => wire.Publisher.SetInControl(false));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void The_Deriver_Ignores_A_Non_Finite_Sample(float bad)
    {
        var clean = new BodyDynamicsDeriver();
        var dirty = new BodyDynamicsDeriver();
        for (int i = 0; i < 40; i++)
        {
            double t = i / 60.0;
            var position = new Vector3(0, 0, (float)(10 * t * t));
            clean.Sample(t, position, Quaternion.Identity);
            dirty.Sample(t, position, Quaternion.Identity);
            if (i == 20)
            {
                dirty.Sample(t + 0.001, new Vector3(bad, 0, 0), Quaternion.Identity);
                dirty.Sample(t + 0.002, position, new Quaternion(bad, 0, 0, 1));
                dirty.Sample(double.NaN, position, Quaternion.Identity);
            }
        }
        Assert.Equal(clean.SpecificForce, dirty.SpecificForce);
        Assert.Equal(clean.AngularVelocity, dirty.AngularVelocity);
    }

    [Fact]
    public void The_Deriver_Falls_Back_To_Position_When_Engine_Velocity_Is_Not_Finite()
    {
        var deriver = new BodyDynamicsDeriver();
        for (int i = 0; i < 40; i++)
            deriver.Sample(i / 60.0, new Vector3(0, 0, i), Quaternion.Identity,
                           hasVelocity: true, engineVelocity: new Vector3(float.NaN, 0, 0));
        Assert.Equal(new Vector3(0, BodyDynamicsDeriver.Gravity, 0), deriver.SpecificForce);
    }
}
