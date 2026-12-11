using System;
using SkyCat;

namespace SkyCat.Tests
{
  // covers the radio-catalog surface of CatCommandSender that does not require an open serial port
  public class CatCommandSenderTests
  {
    private static CatCommandSender NewSender() => new();


    [Fact]
    public void InjectedTransportUsesWirelessRigWithoutOpeningComPort()
    {
      var transport = new TestCivTransport();
      var sender = new CatCommandSender(transport: transport);
      sender.SelectRadio("30850");
      sender.SetupRadio(OperatingMode.Simplex);
      Assert.Equal("IC-705-wireless", sender.RadioName);
      Assert.False(sender.SerialPort.IsOpen);
      Assert.Contains(transport.Writes, frame => frame.SequenceEqual(
        new byte[] { 0xFE, 0xFE, 0xA4, 0xE0, 0x0F, 0, 0xFD }));
      Assert.Equal("432080000", sender.SendCommand(CatCommand.read_rx_frequency));
    }

    [Fact]
    public void Ic705UsesNativeCwAndMeterAddress()
    {
      var transport = new TestCivTransport();
      var sender = new CatCommandSender(transport: transport);
      sender.SelectRadio("30850");
      sender.SendIcomCwMessage("TEST");
      sender.StopIcomCwMessage();
      Assert.Equal(new byte[] { 0xFE, 0xFE, 0xA4, 0xE0, 0x17, 0xFF, 0xFD }, transport.Writes.Last());
      sender.SetIcomRfGain(128);
      Assert.Equal(new byte[] { 0xFE, 0xFE, 0xA4, 0xE0, 0x14, 2, 1, 0x28, 0xFD }, transport.Writes.Last());
      Assert.Equal(new byte[] { 0xFE, 0xFE, 0xA4, 0xE0, 0x15, 2, 0xFD }, IcomMeterCivCodec.BuildRead(2, 0xA4));
    }

    [Fact]
    public void Ic705FixedEdgeUsesBcdRangeAndThreeEdges()
    {
      var result = skycatd.IcomScopeCommands.BuildIc705Write(["U", "SCOPE_FIXED_EDGE", "17", "3", "432000000", "433000000"]);
      Assert.Equal(0x1E, result.Subcommand);
      Assert.Equal(0x17, result.Payload[0]);
      Assert.Throws<ArgumentException>(() => skycatd.IcomScopeCommands.BuildIc705Write(["U", "SCOPE_EDGE", "MAIN", "4"]));
    }

    [Fact]
    public void Ic705AfGainUsesHardwareRegisterAndReadbackOnBothEndpoints()
    {
      var transport = new TestCivTransport();
      var interpreter = new skycatd.CommandInterpreter(
        new skycatd.Options { Model = "30850", RigFile = "WLAN" }, null, transport);
      Assert.Equal("RPRT 0", interpreter.Execute("U AF_GAIN 128"));
      Assert.Equal("128", interpreter.Execute("U AF_GAIN_READ"));
      Assert.Contains(transport.Writes, frame => frame.SequenceEqual(
        new byte[] { 0xFE, 0xFE, 0xA4, 0xE0, 0x14, 0x01, 1, 0x28, 0xFD }));
      Assert.Equal("OK", skycatd.IcomSwitchCommands.Execute(interpreter.CommandSender, "SET AF_GAIN 0255"));
      Assert.Equal("VALUE 0255", skycatd.IcomSwitchCommands.Execute(interpreter.CommandSender, "GET AF_GAIN"));
      Assert.Equal("ERR INVALID", skycatd.IcomSwitchCommands.Execute(interpreter.CommandSender, "GET DATA_OFF"));
      Assert.Equal("RPRT -1", interpreter.Execute("U AF_GAIN 256"));
      transport.IgnoreAfGainWrite = true;
      Assert.Equal("RPRT -9", interpreter.Execute("U AF_GAIN 1"));
      Assert.Equal("ERR RADIO", skycatd.IcomSwitchCommands.Execute(interpreter.CommandSender, "SET AF_GAIN 0001"));
      Assert.Equal("255", interpreter.Execute("U AF_GAIN_READ"));
    }

    private sealed class TestCivTransport : ICatTransport
    {
      private readonly Queue<byte> replies = new();
      private byte[] afGain = [0, 0];
      public bool IgnoreAfGainWrite { get; set; }
      public List<byte[]> Writes { get; } = new();
      public string Description => "test WLAN";
      public bool IsOpen => true;
      public int BytesToRead => replies.Count;
      public int ReadTimeout { get; set; }
      public bool? EchoExpected => false;
      public void Open() { }
      public void Close() { }
      public void Write(byte[] buffer, int offset, int count)
      {
        var frame = buffer.AsSpan(offset, count).ToArray();
        Writes.Add(frame);
        byte[] reply = frame[4] == 0x25
          ? [0xFE, 0xFE, 0xE0, 0xA4, 0x25, 0, 0, 0, 0x08, 0x32, 0x04, 0xFD]
          : [0xFE, 0xFE, 0xE0, 0xA4, 0xFB, 0xFD];
        if (frame[4] == 0x14 && frame[5] == 0x01)
        {
          if (frame.Length == 9 && !IgnoreAfGainWrite) afGain = frame[6..8];
          if (frame.Length == 7) reply = [0xFE, 0xFE, 0xE0, 0xA4, 0x14, 0x01, .. afGain, 0xFD];
        }
        foreach (byte value in reply) replies.Enqueue(value);
      }
      public int Read(byte[] buffer, int offset, int count)
      {
        if (replies.Count == 0) throw new TimeoutException();
        int n = Math.Min(count, replies.Count);
        for (int i = 0; i < n; i++) buffer[offset + i] = replies.Dequeue();
        return n;
      }
      public int ReadByte() => replies.Count != 0 ? replies.Dequeue() : throw new TimeoutException();
    }

    [Fact]
    public void LoadsAllShippedRadios()
    {
      var sender = NewSender();
      Assert.NotEmpty(sender.RadioNames);
      Assert.Contains("TS-2000", sender.RadioNames);
      Assert.Contains("IC-9700", sender.RadioNames);
    }

    [Fact]
    public void GetModelsMapsIdToName()
    {
      var models = NewSender().GetModels();
      Assert.Equal("TS-2000", models[2014]);
    }

    [Fact]
    public void EveryRadioHasAUniqueId()
    {
      // GetModels builds an id-keyed dictionary and throws on a duplicate id, so this guards against
      // two rig files colliding (as IC-705 and IC-705-wireless once did on id 3085)
      var sender = NewSender();
      var models = sender.GetModels();
      Assert.Equal(sender.RadioNames.Length, models.Count);
    }

    [Fact]
    public void GetRadioNameResolvesByIdAndByName()
    {
      var sender = NewSender();
      Assert.Equal("TS-2000", sender.GetRadioName("2014"));
      Assert.Equal("TS-2000", sender.GetRadioName("TS-2000"));
    }

    [Fact]
    public void GetRadioNameThrowsForUnknownModel()
    {
      Assert.Throws<ArgumentException>(() => NewSender().GetRadioName("does-not-exist"));
    }

    [Fact]
    public void SelectRadioSetsRadioNameAndCommandSet()
    {
      var sender = NewSender();
      sender.SelectRadio("IC-9700");
      Assert.Equal("IC-9700", sender.RadioName);
      Assert.NotNull(sender.CommandSet);
    }

    [Fact]
    public void ListModelsIncludesKnownRadio()
    {
      Assert.Contains("TS-2000", NewSender().ListModels());
    }

    [Fact]
    public void ListCapabilitiesReturnsJsonForSelectedRadio()
    {
      var json = NewSender().ListCapabilities("IC-9700");
      Assert.Contains("\"model\":\"IC-9700\"", json);
    }

    [Fact]
    public void ListAllCapabilitiesReturnsJsonArray()
    {
      var json = NewSender().ListAllCapabilities();
      Assert.StartsWith("[", json);
      Assert.Contains("TS-2000", json);
    }

    [Theory]
    [InlineData(new byte[] { 0x00 })]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x00 })]
    public void ZeroOnlyTransportPaddingIsBenign(byte[] bytes)
    {
      Assert.True(CatCommandSender.IsZeroPadding(bytes));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x00, 0xFE, 0x00 })]
    [InlineData(new byte[] { 0xFD })]
    public void NonZeroOrEmptyTransportDataIsNotZeroPadding(byte[] bytes)
    {
      Assert.False(CatCommandSender.IsZeroPadding(bytes));
    }


    [Theory]
    [InlineData(new byte[] { 0xFE, 0xFE, 0xE0, 0xA4, 0x27 })]
    [InlineData(new byte[] { 0xFE, 0xFE, 0xE0, 0xAC, 0x27 })]
    public void Ic705AndIc905PartialScopeHeadersAreAsynchronous(byte[] bytes)
    {
      Assert.True(CatCommandSender.IsPartialIcomScopeHeader(bytes));
    }

    [Theory]
    [InlineData(new byte[] { 0xFE })]
    [InlineData(new byte[] { 0xFE, 0xFE, 0xE0, 0xA2, 0x27 })]
    public void PartialIcomScopeHeaderIsExpectedAsynchronousTraffic(byte[] bytes)
    {
      Assert.True(CatCommandSender.IsPartialIcomScopeHeader(bytes));
    }

    [Theory]
    [InlineData(new byte[] { 0xFE, 0xFE, 0xE0, 0xA2, 0x27, 0x00 })]
    [InlineData(new byte[] { 0xFE, 0xFE, 0xE0, 0xA2, 0x03 })]
    [InlineData(new byte[] { 0xFE, 0xFE, 0xA2, 0xE0, 0x27 })]
    [InlineData(new byte[] { })]
    public void CompleteOrUnrelatedCivDataIsNotPartialScopePrefix(byte[] bytes)
    {
      Assert.False(CatCommandSender.IsPartialIcomScopeHeader(bytes));
    }

    [Fact]
    public void CommandsAreUnavailableBeforeSetup()
    {
      // ListAvailableCommands has not run yet, so nothing is available
      Assert.False(NewSender().IsCommandAvailable(CatCommand.read_rx_frequency));
    }

    [Fact]
    public void TeardownBeforeSetupDoesNothing()
    {
      // a client may disconnect, or skycatd may exit, before the radio was ever set up
      var sender = NewSender();
      sender.SelectRadio("IC-9700");
      sender.TeardownRadio();
      Assert.False(sender.IsSetUp);
    }

    [Fact]
    public void FailedModeSwitchKeepsCurrentModeAndTeardownDoesNotThrow()
    {
      // IC-905 has no duplex group. the setup command itself fails because the port is closed,
      // but the radio counts as set up, since a real setup may fail after changing some settings
      var sender = NewSender();
      sender.SelectRadio("IC-905");
      Assert.Throws<InvalidOperationException>(() => sender.SetupRadio(OperatingMode.Simplex));
      Assert.True(sender.IsSetUp);

      // switching to a missing mode fails without changing the state
      Assert.Throws<ArgumentException>(() => sender.SetupRadio(OperatingMode.Duplex));
      Assert.True(sender.IsSetUp);
      Assert.True(sender.IsCommandAvailable(CatCommand.read_rx_frequency));

      // the client disconnects
      sender.TeardownRadio();
      Assert.False(sender.IsSetUp);
      Assert.False(sender.IsCommandAvailable(CatCommand.read_rx_frequency));
    }
  }
}
