using System.IO.Ports;
using System.Text;
using Microsoft.Extensions.Logging;
using static SkyCat.CatCommandSet;

namespace SkyCat
{
  public class InvalidReplyException : Exception
  {
    public InvalidReplyException(string message) : base(message) { }
  }

  public class CatCommandSender
  {
    private readonly Dictionary<string, CatCommandSet> CommandSets = new();
    public CatCommandSet CommandSet;
    private CatCommandGroup? CommandGroup;
    private CatCommand[] AvailableWhenReceiving = [];
    private CatCommand[] AvailableWhenTransmitting = [];
    public readonly SerialPort SerialPort = new();
    public ICatTransport Transport { get; }
    public ILogger? Log;
    private OperatingMode OperatingMode;
    private readonly ScopeFrameTap ScopeTap;

    public event Action<byte[]>? ScopeFrameReceived;

    public string[] RadioNames => CommandSets.Keys.ToArray();
    public string? RadioName {get; private set; }
    public bool Transmitting {get; private set; }
    public bool IsSetUp {get; private set; }

    // Observed PTT state is not ownership: read_ptt may report a transmitter
    // keyed from the front panel or another controller. Track only PTT that
    // SkyCAT itself requested so shutdown never unkeys an unrelated transmission.
    private bool PttOwnedByCommand;
    private bool PttOnAttempted;
    public bool PttMayBeOwnedByCommand => PttOwnedByCommand || PttOnAttempted;
    


    public CatCommandSender(ILogger? log = null, ICatTransport? transport = null)
    {
      Log = log;
      Transport = transport ?? new SerialCatTransport(SerialPort);
      ScopeTap = new ScopeFrameTap(frame => ScopeFrameReceived?.Invoke(frame));

      // Scope output can exceed the default System.IO.Ports receive buffer between
      // Doppler/CAT transactions. Keep enough headroom for several complete IC-9700
      // sweeps so the virtual COM driver does not drop sequence chunks.
      SerialPort.ReadBufferSize = 64 * 1024;

      string pathToCommandSets = Path.Combine(AppContext.BaseDirectory, "Rigs");
      ReadCommandSets(pathToCommandSets);
    }

    private void ReadCommandSets(string pathToCommandSets)
    {
      var fileNames = Directory.GetFiles(pathToCommandSets, "*.json");

      foreach (var fileName in fileNames)
        try
        {
          string name = Path.GetFileNameWithoutExtension(fileName);
          string json = File.ReadAllText(fileName);
          var commandSet = FromJson(json);
          CommandSets.Add(name, commandSet);
        }
        catch (Exception ex)
        {
          Log?.LogCritical(ex, $"Error loading command set '{fileName}'");
          throw;
        }

      if (CommandSets.Count == 0) throw new Exception($"No valid command sets found in {pathToCommandSets}");
    }

    public Dictionary<int, string> GetModels()
    {
      return CommandSets.Select(kv => new { kv.Value.Id, Name = kv.Key }).ToDictionary(x => x.Id, x => x.Name);
    }

    public string GetRadioName(string radioId)
    {
      if (CommandSets.Keys.Contains(radioId)) return radioId;

      return CommandSets.FirstOrDefault(kv => kv.Value.Id.ToString() == radioId).Key
        ?? throw new ArgumentException($"Command set for radio model {radioId} is not available");
    }

    public bool IsCommandAvailable(CatCommand command)
    {
      var availableCommands = Transmitting ? AvailableWhenTransmitting : AvailableWhenReceiving;
      return availableCommands.Contains(command);
    }

    public void SelectRadio(string model)
    {
      RadioName = GetRadioName(model);

      string message = $"Radio model: '{RadioName}'";
      if (RadioName != model) message += $" ({model})";
      Log?.LogInformation(message);

      // radio name
      if (string.IsNullOrEmpty(RadioName)) throw new ArgumentException("radio name is blank");
      RadioName = RadioName;

      // radio's command set
      if (!CommandSets.ContainsKey(RadioName)) throw new ArgumentException($"Command set for '{RadioName}' is not available");
      CommandSet = CommandSets[RadioName];
    }

    public void SetupRadio(OperatingMode operatingMode)
    {
      Log?.LogInformation($"Setting up radio '{RadioName}' ({operatingMode})");

      // radio's commands for the given radio type.
      // if the radio has no such mode, fail before changing any state, the current mode stays set up
      var commandGroup = (CatCommandGroup?)CommandSet!.GetType().GetProperty($"{operatingMode}")!.GetValue(CommandSet, null);
      if (commandGroup == null) throw new ArgumentException($"Radio '{RadioName}' has no {operatingMode} mode");

      // switching modes: undo the setup of the previous mode first
      if (IsSetUp && operatingMode != OperatingMode) TeardownRadio();

      OperatingMode = operatingMode;
      CommandGroup = commandGroup;
      ListAvailableCommands();

      // set up radio. the flag is set first because setup may fail after changing some settings
      IsSetUp = true;
      SendCommand(CatCommand.setup, null, true);
    }

    // release the radio: un-key it and restore the settings changed by setup, e.g., turn CI-V transceive
    // back on, so that other programs can use the radio. called when the last client disconnects,
    // when switching to another mode, and on exit
    public void TeardownRadio()
    {
      if (!IsSetUp) return;
      IsSetUp = false;

      // commands are not available until the next setup
      AvailableWhenReceiving = [];
      AvailableWhenTransmitting = [];

      try
      {
        // a client that crashed while transmitting must not leave the radio keyed
        if (PttMayBeOwnedByCommand && Transport.IsOpen &&
            CommandGroup?.GetValueOrDefault(CatCommand.write_ptt_off) != null)
        {
          Log?.LogWarning($"Radio '{RadioName}' is still transmitting, turning PTT off");
          SendCommand(CatCommand.write_ptt_off, null, true);
        }
      }
      catch (Exception ex)
      {
        Log?.LogError($"PTT off failed: {ex.Message}");
      }
      // A failed PTT OFF is intentionally not treated as a successful
      // release. Preserve the attempted/owned flags for final shutdown retry.
      // Never restore mode/transceive settings while a locally asserted PTT
      // might still be keyed. Failed OFF remains pending for the owner-aware
      // shutdown retry; observed PTT from other controllers is not ownership.
      if (PttMayBeOwnedByCommand)
      {
        Log?.LogWarning("Delaying radio teardown: SkyCAT PTT release remains uncertain.");
        return;
      }
      if (CommandGroup?.GetValueOrDefault(CatCommand.teardown) == null) return;
      if (!Transport.IsOpen) return;

      Log?.LogInformation($"Tearing down radio '{RadioName}' ({OperatingMode})");
      try
      {
        SendCommand(CatCommand.teardown, null, true);
      }
      catch (Exception ex)
      {
        Log?.LogError($"Teardown failed: {ex.Message}");
      }
    }

    private void ListAvailableCommands()
    {
      AvailableWhenReceiving = CommandGroup!.Where(kv => kv.Value != null && kv.Value.Restriction != CatRestriction.when_transmitting).Select(kv => kv.Key).ToArray();
      AvailableWhenTransmitting = CommandGroup!.Where(kv => kv.Value != null && kv.Value.Restriction != CatRestriction.when_receiving).Select(kv => kv.Key).ToArray();
    }

    public string ListModels()
    {
      var modelList = new List<string>();
      modelList.Add("Rig #    Model");
      foreach (var kv in GetModels())
        modelList.Add($"{kv.Key:D4}     {kv.Value}");
      return string.Join(Environment.NewLine, modelList);
    }

    public string ListAllCapabilities()
    {
      var list = new List<string>();

      foreach (var radio in RadioNames)
        list.Add(ListCapabilities(radio));

      return $"[{string.Join(",\n", list)}]";
    }

    public string ListCapabilities(string? model = null)
    {
      model ??= RadioName;
      return RadioCapabilities.FromCatCommandSet(model!, CommandSets[model!]).ToJson();
    }



    public bool IsIc705 => RadioName is "IC-705" or "IC-705-wireless";
    public bool SupportsIcomSingleOrDual => IsIc705 || RadioName == "IC-9700";
    private byte IcomAddress => IsIc705 ? (byte)0xA4 : (byte)0xA2;

    public void SetIcomScopeSweepFast()
    {
      if (!Transport.IsOpen)
        throw new InvalidOperationException("Serial port is not open");

      if (!SupportsIcomSingleOrDual)
        throw new InvalidOperationException(
          $"Scope sweep speed control is only implemented for IC-9700, current radio is '{RadioName}'.");

      // IC-9700 CI-V 27 1A:
      // receiver 00=MAIN / 01=SUB, speed 00=FAST / 01=MID / 02=SLOW.
      // Configure both scopes so Auto/MAIN/SUB selection in SkyRoof never inherits
      // a slow front-panel setting left behind by a previous RS-BA1 session.
      foreach (byte receiver in IsIc705 ? new byte[] { 0x00 } : new byte[] { 0x00, 0x01 })
      {
        var message = new CatMessage
        {
          Command = new byte?[]
          {
            0xFE, 0xFE, IcomAddress, 0xE0,
            0x27, 0x1A, receiver, 0x00,
            0xFD
          },
          Reply = new byte?[]
          {
            0xFE, 0xFE, 0xE0, IcomAddress, 0xFB, 0xFD
          },
          Comment =
            receiver == 0
              ? "MAIN scope sweep speed FAST"
              : "SUB scope sweep speed FAST"
        };

        _ = SendMessage(message);
      }
    }


    /// <summary>
    /// IC-9700 auxiliary setting read for the dedicated Switch port only.
    /// Replies must match the requested CI-V selector exactly, never a scope
    /// waveform or another command's unsolicited response.
    /// </summary>
    public byte[] ReadIcomSwitchSetting(byte[] selector, int dataLength)
    {
      ValidateIcomScopeTransport();
      if (selector.Length is < 1 or > 4 || dataLength is < 1 or > 3)
        throw new ArgumentException("Invalid auxiliary CI-V selector/length.");
      DumpUnexpectedBytes();
      byte[] request = new byte[selector.Length + 5];
      request[0] = 0xFE; request[1] = 0xFE;
      request[2] = IcomAddress; request[3] = 0xE0;
      Array.Copy(selector, 0, request, 4, selector.Length);
      request[^1] = 0xFD;
      Transport.Write(request, 0, request.Length);
      SkipEcho(request);

      long deadline = Environment.TickCount64 + 1500;
      while (Environment.TickCount64 < deadline)
      {
        byte[]? frame = ReceiveCivFrame(
          (int)Math.Max(1, deadline - Environment.TickCount64));
        if (frame == null) break;
        if (frame.Length == 6 && frame[0] == 0xFE && frame[1] == 0xFE &&
            frame[2] == 0xE0 && frame[3] == IcomAddress &&
            frame[4] == 0xFA && frame[5] == 0xFD)
          throw new InvalidReplyException("IC-9700 rejected auxiliary setting read.");

        if (frame.Length != selector.Length + dataLength + 5 ||
            frame[0] != 0xFE || frame[1] != 0xFE ||
            frame[2] != 0xE0 || frame[3] != IcomAddress || frame[^1] != 0xFD ||
            !frame.AsSpan(4, selector.Length).SequenceEqual(selector))
          continue;

        return frame.AsSpan(4 + selector.Length, dataLength).ToArray();
      }
      Transport.ReplyTimedOut();
      throw new TimeoutException("IC-9700 auxiliary CI-V readback timed out.");
    }

    // AF gain is a distinct hardware register, not Windows mixer volume.
    public int ReadIcomAfGain()
    {
      if (!IsIc705) throw new NotSupportedException("Hardware AF gain requires IC-705.");
      return IcomRfGainCodec.Decode(ReadIcomSwitchSetting([0x14, 0x01], 2));
    }

    public void SetIcomAfGain(int gain)
    {
      if (!IsIc705) throw new NotSupportedException("Hardware AF gain requires IC-705.");
      WriteIcomSwitchSetting([0x14, 0x01], IcomRfGainCodec.Encode(gain));
      if (ReadIcomAfGain() != gain)
        throw new InvalidReplyException("IC-705 AF gain readback differs.");
    }

    public void PrepareIc705WlanModulation()
    {
      if (!IsIc705) return;
      byte split = ReadIcomSwitchSetting([0x0F], 1)[0];
      byte[] mode = ReadIcomSwitchSetting([0x26, split == 1 ? (byte)1 : (byte)0], 3);
      if (mode[1] > 1) throw new InvalidReplyException("Invalid IC-705 DATA mode.");
      byte[] selector = [0x1A, 0x05, 0x01, mode[1] == 1 ? (byte)0x19 : (byte)0x18];
      if (ReadIcomSwitchSetting(selector, 1)[0] == 3) return;
      WriteIcomSwitchSetting(selector, [3]);
      if (ReadIcomSwitchSetting(selector, 1)[0] != 3)
        throw new InvalidReplyException("IC-705 WLAN MOD readback differs.");
    }

    public void WriteIcomSwitchSetting(byte[] selector, byte[] data)
    {
      ValidateIcomScopeTransport();
      if (selector.Length is < 2 or > 4 || data.Length is < 1 or > 2)
        throw new ArgumentException("Invalid auxiliary CI-V write.");
      var command = new byte?[5 + selector.Length + data.Length];
      command[0] = 0xFE; command[1] = 0xFE;
      command[2] = IcomAddress; command[3] = 0xE0;
      for (int i = 0; i < selector.Length; i++)
        command[i + 4] = selector[i];
      for (int i = 0; i < data.Length; i++)
        command[i + 4 + selector.Length] = data[i];
      command[^1] = 0xFD;
      _ = SendMessage(new CatMessage {
        Command = command,
        Reply = new byte?[] { 0xFE, 0xFE, 0xE0, IcomAddress, 0xFB, 0xFD },
        Comment = "IC-9700 dedicated auxiliary switch setting"
      });
    }

    /// <summary>
    /// Send a validated IC-9700 CI-V Command 17 CW message. The radio itself
    /// transmits the text only when it is in CW/CW-R and either BK-IN or a TX
    /// switch is active. Higher layers deliberately preflight those conditions
    /// before calling this method.
    /// </summary>
    public void SendIcomCwMessage(string text)
    {
      ValidateIcomScopeTransport();
      byte[] frame =
        IcomCwMessageCodec.BuildSend(text);
      frame[2] = IcomAddress;

      _ = SendMessage(new CatMessage {
        Command =
          frame.Select(b => (byte?)b).ToArray(),
        Reply =
          new byte?[] {
            0xFE, 0xFE,
            0xE0, IcomAddress,
            0xFB, 0xFD
          },
        Comment =
          "IC-9700 CW Command 17 message"
      });
    }

    /// <summary>
    /// Fail-safe stop for an in-progress IC-9700 Command 17 message. The stop
    /// data byte is binary FF, not the two ASCII characters 'F''F'.
    /// </summary>
    public void StopIcomCwMessage()
    {
      ValidateIcomScopeTransport();
      byte[] frame =
        IcomCwMessageCodec.BuildStop();
      frame[2] = IcomAddress;

      _ = SendMessage(new CatMessage {
        Command =
          frame.Select(b => (byte?)b).ToArray(),
        Reply =
          new byte?[] {
            0xFE, 0xFE,
            0xE0, IcomAddress,
            0xFB, 0xFD
          },
        Comment =
          "IC-9700 CW Command 17 stop"
      });
    }

    /// <summary>
    /// Read IC-9700 BK-IN state through CI-V 16 47.
    /// 0=OFF, 1=Semi BK-IN, 2=Full BK-IN.
    /// </summary>
    public int ReadIcomBreakInMode()
    {
      byte[] value =
        ReadIcomSwitchSetting(
          new byte[] { 0x16, 0x47 },
          1);

      if (value.Length != 1 ||
          value[0] > 2)
        throw new InvalidReplyException(
          "IC-9700 returned an invalid BK-IN value.");

      return value[0];
    }

    /// <summary>
    /// Read IC-9700 keying-speed control 14 0C as normalized raw 0..255.
    /// The radio encodes this control as four decimal BCD digits 0000..0255.
    /// </summary>
    public int ReadIcomKeySpeedRaw()
    {
      byte[] value =
        ReadIcomSwitchSetting(
          new byte[] { 0x14, 0x0C },
          2);

      if (value.Length != 2)
        throw new InvalidReplyException(
          "IC-9700 returned an invalid key-speed value.");

      int d0 = value[0] >> 4;
      int d1 = value[0] & 0x0F;
      int d2 = value[1] >> 4;
      int d3 = value[1] & 0x0F;

      if (d0 > 9 ||
          d1 > 9 ||
          d2 > 9 ||
          d3 > 9)
        throw new InvalidReplyException(
          "IC-9700 returned malformed key-speed BCD.");

      int raw =
        d0 * 1000 +
        d1 * 100 +
        d2 * 10 +
        d3;

      if (raw is < 0 or > 255)
        throw new InvalidReplyException(
          "IC-9700 key-speed value is outside 0000..0255.");

      return raw;
    }

    /// <summary>
    /// Write IC-9700 keying-speed control 14 0C as normalized raw 0..255.
    /// The radio requires four decimal BCD digits 0000..0255.
    /// Verification is deliberately performed by the CW protocol layer so the
    /// caller can distinguish a confirmed write from an ACK-only transaction.
    /// </summary>
    public void SetIcomKeySpeedRaw(int raw)
    {
      if (raw is < 0 or > 255)
        throw new ArgumentOutOfRangeException(nameof(raw));

      int thousands = raw / 1000;
      int hundreds = (raw / 100) % 10;
      int tens = (raw / 10) % 10;
      int ones = raw % 10;

      WriteIcomSwitchSetting(
        new byte[] { 0x14, 0x0C },
        new byte[]
        {
          (byte)((thousands << 4) | hundreds),
          (byte)((tens << 4) | ones)
        });
    }

    /// <summary>
    /// Change the hardware RF gain of the IC-9700 through its existing CAT
    /// transport. RS-BA1's *audio* gain is intentionally not controlled here.
    /// This method is invoked under CatServer.commandLock.
    /// </summary>
    public void SetIcomRfGain(int gain)
    {
      ValidateIcomScopeTransport();
      byte[] command = IcomRfGainCodec.BuildWrite(gain, IcomAddress);
      _ = SendMessage(new CatMessage {
        Command = command.Select(b => (byte?)b).ToArray(),
        Reply = new byte?[] { 0xFE, 0xFE, 0xE0, IcomAddress, 0xFB, 0xFD },
        Comment = "IC-9700 RF gain 14 02"
      });
    }

    /// <summary>Read the real RF gain register, without using cached values.</summary>
    public int ReadIcomRfGain()
    {
      ValidateIcomScopeTransport();
      DumpUnexpectedBytes();

      byte[] query = IcomRfGainCodec.BuildRead(IcomAddress);
      Transport.Write(query, 0, query.Length);
      SkipEcho(query);

      long deadline = Environment.TickCount64 + 1500;
      int skipped = 0;
      while (Environment.TickCount64 < deadline)
      {
        byte[]? frame = ReceiveCivFrame(
          (int)Math.Max(1, deadline - Environment.TickCount64));
        if (frame == null)
          break;

        if (frame.SequenceEqual(
              new byte[] { 0xFE, 0xFE, 0xE0, IcomAddress, 0xFA, 0xFD }))
          throw new InvalidReplyException("IC-9700 rejected RF gain read.");

        if (IcomRfGainCodec.TryExtractReadReply(frame, out int gain, IcomAddress))
          return gain;

        // The 27 00 waveform is already forwarded to ScopeTap by
        // ReceiveCivFrame; never treat it as a gain reply.
        skipped++;
      }

      Transport.ReplyTimedOut();
      throw new TimeoutException(
        $"No IC-9700 14 02 RF gain readback ({skipped} unrelated frames).");
    }

    /// <summary>
    /// Execute an IC-9700 CI-V 27 xx scope write under CatServer's shared
    /// command lock. The built-in CI-V receive path filters unsolicited
    /// waveform 27 00 frames while awaiting a radio FB/FA acknowledgement.
    /// </summary>
    public void WriteIcomScope(byte subCommand, params byte[] data)
    {
      ValidateIcomScopeTransport();
      var command = new byte?[7 + data.Length];
      command[0] = 0xFE;
      command[1] = 0xFE;
      command[2] = IcomAddress;
      command[3] = 0xE0;
      command[4] = 0x27;
      command[5] = subCommand;
      for (int i = 0; i < data.Length; i++) command[6 + i] = data[i];
      command[^1] = 0xFD;

      _ = SendMessage(new CatMessage {
        Command = command,
        Reply = new byte?[] { 0xFE, 0xFE, 0xE0, IcomAddress, 0xFB, 0xFD },
        Comment = $"IC-9700 scope 27 {subCommand:X2} write"
      });
    }

    /// <summary>
    /// Query a scope parameter. The reply echoes the 27 xx subcommand and
    /// all selector bytes before the data; strict validation prevents treating
    /// a stray asynchronous CI-V frame as the requested value.
    /// </summary>
    public byte[] ReadIcomScope(
      byte subCommand, int expectedValueBytes, params byte[] selectors)
    {
      ValidateIcomScopeTransport();
      if (expectedValueBytes <= 0 || expectedValueBytes > 32)
        throw new ArgumentOutOfRangeException(nameof(expectedValueBytes));

      DumpUnexpectedBytes();
      byte[] request = new byte[7 + selectors.Length];
      request[0] = 0xFE;
      request[1] = 0xFE;
      request[2] = IcomAddress;
      request[3] = 0xE0;
      request[4] = 0x27;
      request[5] = subCommand;
      selectors.CopyTo(request, 6);
      request[^1] = 0xFD;

      Log?.LogTrace("  Scope query: {Hex}", BitConverter.ToString(request));
      Transport.Write(request, 0, request.Length);
      SkipEcho(request);

      // Scope register readback is low-priority. A silent 27 xx query must
      // not monopolize the serial CAT owner and delay live PTT/Doppler writes.
      const int timeoutMs = 350;
      long deadline = Environment.TickCount64 + timeoutMs;
      int skipped = 0;
      while (Environment.TickCount64 < deadline)
      {
        byte[]? frame = ReceiveCivFrame(
          (int)Math.Max(1, deadline - Environment.TickCount64));
        if (frame == null) break;
        if (frame.Length == 6 &&
            frame[0] == 0xFE && frame[1] == 0xFE &&
            frame[2] == 0xE0 && frame[3] == IcomAddress &&
            frame[4] == 0xFA && frame[5] == 0xFD)
          throw new InvalidReplyException(
            $"Radio rejected scope query 27 {subCommand:X2}.");

        if (IcomScopeCivCodec.TryExtractQueryReply(
              frame, subCommand, selectors, expectedValueBytes,
              out byte[] value, IcomAddress))
          return value;

        skipped++;
      }

      Transport.ReplyTimedOut();
      throw new TimeoutException(
        $"No matching CI-V response to 27 {subCommand:X2} " +
        $"({BitConverter.ToString(selectors)}); skipped {skipped} unrelated frames.");
    }

    /// <summary>
    /// Read an IC-9700 Network setting using the existing serial CI-V owner.
    /// Only the documented, read-only 1A 05 01 xx registers are exposed.
    /// </summary>
    public byte[] ReadIcomNetwork(byte setting, int expectedValueBytes)
    {
      if (!string.Equals(RadioName, "IC-9700", StringComparison.OrdinalIgnoreCase))
        throw new NotSupportedException("Network readback requires IC-9700.");
      if (!Transport.IsOpen)
        throw new InvalidOperationException("SkyCAT serial CAT port is not connected.");

      int size = setting switch {
        0x39 => 8, // DHCP IP (also returns static IP when DHCP is disabled)
        0x45 => 1, // Network Control enabled
        0x47 or 0x48 or 0x49 => 3, // UDP ports
        _ => throw new ArgumentOutOfRangeException(nameof(setting))
      };
      if (expectedValueBytes != size)
        throw new ArgumentException("Unexpected network register size.", nameof(expectedValueBytes));

      DumpUnexpectedBytes();
      byte[] request = { 0xFE, 0xFE, 0xA2, 0xE0, 0x1A, 0x05, 0x01, setting, 0xFD };
      Transport.Write(request, 0, request.Length);
      SkipEcho(request);

      const int timeoutMs = 1500;
      long deadline = Environment.TickCount64 + timeoutMs;
      int skipped = 0;
      while (Environment.TickCount64 < deadline)
      {
        byte[]? frame = ReceiveCivFrame(
          (int)Math.Max(1, deadline - Environment.TickCount64));
        if (frame == null) break;
        if (frame.AsSpan().SequenceEqual(
              new byte[] { 0xFE, 0xFE, 0xE0, 0xA2, 0xFA, 0xFD }))
          throw new InvalidReplyException($"Radio rejected network read 01 {setting:X2}.");

        if (IcomNetworkCivCodec.TryExtractQueryReply(
              frame, setting, size, out byte[] value))
          return value;
        skipped++;
      }
      throw new TimeoutException(
        $"No matching response to network read 01 {setting:X2}; skipped {skipped} unrelated CI-V frames.");
    }

    /// <summary>Read the IC-9700's actual 15 xx meter through the existing
    /// SkyCAT CI-V session, serialized with Doppler and PTT commands.</summary>
    private const int MeterReadTimeoutMs = 250;
    private int MeterReadSuccessCount;

    public int ReadIcomMeter(byte subcommand)
    {
      ValidateIcomScopeTransport();
      if (!IcomMeterCivCodec.ValidMeter(subcommand))
        throw new ArgumentOutOfRangeException(nameof(subcommand));

      DumpUnexpectedBytes();
      byte[] request = IcomMeterCivCodec.BuildRead(subcommand, IcomAddress);
      Transport.Write(request, 0, request.Length);
      SkipEcho(request);

      // Meter traffic is nonessential: bound its serial-owner occupancy so
      // a missing readback cannot delay the next Doppler/PTT transaction for
      // 650 ms. Normal IC-9700 CI-V replies arrive within a few milliseconds.
      long started = Environment.TickCount64;
      long deadline = started + MeterReadTimeoutMs;
      int skipped = 0;
      while (Environment.TickCount64 < deadline)
      {
        byte[]? frame = ReceiveCivFrame(
          (int)Math.Max(1, deadline - Environment.TickCount64));
        if (frame == null) break;
        if (frame.AsSpan().SequenceEqual(
          new byte[] { 0xFE, 0xFE, 0xE0, IcomAddress, 0xFA, 0xFD }))
          throw new InvalidReplyException("IC-9700 meter query rejected.");

        if (IcomMeterCivCodec.TryDecode(frame, subcommand, out int value, IcomAddress))
        {
          long elapsed = Environment.TickCount64 - started;
          int count = Interlocked.Increment(ref MeterReadSuccessCount);
          if (elapsed >= 100 || count % 24 == 0)
            Log?.LogInformation(
              "IC-9700 meter CI-V 15 {Kind:X2}: raw={Raw}, latency={Elapsed} ms, skipped={Skipped}",
              subcommand, value, elapsed, skipped);
          return value;
        }
        skipped++;
      }
      Transport.ReplyTimedOut();
      throw new TimeoutException(
        $"No IC-9700 meter 15 {subcommand:X2} reply in {MeterReadTimeoutMs} ms; skipped {skipped} unrelated frames.");
    }

    public byte[] ReadIcomFilterRegister(byte[] command)
    {
      string model=RadioName ?? "";
      if(IcomFilterReadbackCodec.ValueSize(model,command)==0)
        throw new ArgumentException("Unsupported filter register.");
      if(!Transport.IsOpen) throw new InvalidOperationException("Serial port is not connected.");
      byte address=CommandSet?.BadReply?[3] ??
        throw new InvalidOperationException("CI-V address unavailable in rig definition.");
      byte[] query=[0xFE,0xFE,address,0xE0,..command,0xFD];
      DumpUnexpectedBytes();
      Transport.Write(query,0,query.Length);
      SkipEcho(query);
      long deadline=Environment.TickCount64+250;
      while(Environment.TickCount64<deadline)
      {
        byte[]? frame=ReceiveCivFrame((int)Math.Max(1,deadline-Environment.TickCount64));
        if(frame==null) break;
        if(frame.AsSpan().SequenceEqual(new byte[]{0xFE,0xFE,0xE0,address,0xFA,0xFD}))
          throw new InvalidReplyException("Filter register rejected.");
        if(IcomFilterReadbackCodec.Matches(model,address,command,frame)) return frame;
      }
      Transport.ReplyTimedOut();
      throw new TimeoutException("Filter register response timed out.");
    }

    private void ValidateIcomScopeTransport()
    {
      if (!SupportsIcomSingleOrDual)
        throw new NotSupportedException("Unsupported Icom CI-V model.");
      if (!Transport.IsOpen)
        throw new InvalidOperationException("SkyCAT serial CAT port is not connected.");
    }


    //----------------------------------------------------------------------------------------------
    //                                send and receive
    //----------------------------------------------------------------------------------------------
    // send command, may require sending more than one CAT message
    public string? SendCommand(CatCommand command, string? paramValue = null, bool isSetup = false)
    {
      if (!Transport.IsOpen) throw new InvalidOperationException("Serial port is not open");

      var commandInfo = CommandGroup!.GetValueOrDefault(command);
      if (commandInfo == null) throw new ArgumentException($"Command {command} not is defined");

      string? returnedValue = null;

      if (command == CatCommand.write_ptt_on)
        PttOnAttempted = true;

      try
      {
        string logMessage = $"  Sending command: {command} {paramValue}";
        if (isSetup) Log?.LogInformation(logMessage); else Log?.LogDebug(logMessage);

        // Send every message in the command sequence. Keep the first parsed
        // return value, but never let a non-null query result suppress trailing
        // cleanup/focus messages (for example: read SUB, then restore MAIN).
        // If a message fails, messages explicitly marked AlwaysExecute are still
        // attempted before the original exception is rethrown.
        returnedValue = SendMessageSequence(
          commandInfo.Messages,
          paramValue,
          isSetup);

        logMessage = $"  Command {command} returned '{returnedValue ?? "OK"}'";
        if (isSetup) Log?.LogInformation(logMessage); else Log?.LogDebug(logMessage);
      }
      catch (InvalidReplyException)
      {
        if (commandInfo.AltMessages == null) throw;

        Log?.LogWarning($"Command {command} rejected by the radio. Trying alternative command.");
        returnedValue = SendMessageSequence(
          commandInfo.AltMessages,
          paramValue,
          isSetup);
        Log?.LogDebug($"Alternative command {command} returned '{returnedValue ?? "OK"}'");
      }

      // Keep observed PTT state and SkyCAT ownership separate.
      if (command == CatCommand.write_ptt_off)
      {
        Transmitting = false;
        PttOwnedByCommand = false;
        PttOnAttempted = false;
      }
      else if (command == CatCommand.write_ptt_on)
      {
        Transmitting = true;
        PttOwnedByCommand = true;
        PttOnAttempted = false;
      }
      else if (command == CatCommand.read_ptt)
      {
        Transmitting = returnedValue == "ON";

        if (!Transmitting)
        {
          // Hardware RX proves there is no SkyCAT-owned PTT left active.
          PttOwnedByCommand = false;
          PttOnAttempted = false;
        }
        else if (PttOnAttempted)
        {
          // A PTT-ON command can time out after the radio already acted on it.
          // A later ON readback confirms that our attempted key may be active.
          PttOwnedByCommand = true;
          PttOnAttempted = false;
        }

        returnedValue = Transmitting ? "1" : "0";
      }

      return returnedValue;
    }

    private string? SendMessageSequence(
      CatMessage[] messages,
      string? paramValue,
      bool isSetup)
    {
      string? returnedValue = null;

      for (int i = 0; i < messages.Length; i++)
      {
        try
        {
          string? messageValue = SendMessage(messages[i], paramValue, isSetup);
          returnedValue ??= messageValue;
        }
        catch
        {
          // A TX-side query/write may have already selected SUB before failing.
          // Do not leave the radio in that intermediate state: run only explicitly
          // designated cleanup messages and preserve the original failure.
          for (int j = i + 1; j < messages.Length; j++)
          {
            CatMessage cleanup = messages[j];
            if (!cleanup.AlwaysExecute) continue;

            try
            {
              _ = SendMessage(cleanup, paramValue, isSetup);
            }
            catch (Exception cleanupEx)
            {
              Log?.LogWarning(
                cleanupEx,
                "CAT cleanup message failed after an earlier command-sequence error: {Comment}",
                cleanup.Comment ?? "<no comment>");
            }
          }

          throw;
        }
      }

      return returnedValue;
    }

    // send CAT message
    private string? SendMessage(CatMessage message, string? paramValue = null, bool isSetup = false)
    {
      DumpUnexpectedBytes();

      byte[] commandBytes = message.Command.Select(b => b ?? 0).ToArray();

      if (message.CommandParam != null)
      {
        int byteCount = message.Command.Count(b => b == null);
        int start = Array.IndexOf(message.Command, null)!;

        int payloadLength =
          message.VariableFrequencyLength &&
          Icom905FrequencyFrame.RequiresSixBytes(paramValue!)
            ? 6
            : byteCount;

        byte[] paramBytes =
          ParamToBytes(message.CommandParam, paramValue, payloadLength);

        if (message.VariableFrequencyLength)
          commandBytes = Icom905FrequencyFrame.ComposeCommand(
            message.Command, paramBytes);
        else
          Array.Copy(paramBytes, 0, commandBytes, start, paramBytes.Length);
      }

      string logMmessage = $"  Sending bytes: {BitConverter.ToString(commandBytes)}";
      if (message.Comment != null) logMmessage += $" ({message.Comment})";
      if (isSetup) Log?.LogInformation(logMmessage); else Log?.LogTrace(logMmessage);
      Transport.Write(commandBytes, 0, commandBytes.Length);

      SkipEcho(commandBytes);
      return ReceiveReply(message, isSetup);
    }

    private void SkipEcho(byte[] commandBytes)
    {
      if (!(Transport.EchoExpected ?? CommandSet!.Echo)) return;

      byte[] receivedBytes = new byte[commandBytes.Length];
      int receivedCount = 0;

      try
      {
        receivedCount = ReceiveBytes(receivedBytes, 0, receivedBytes.Length);

        if (receivedCount < commandBytes.Length)
          throw new InvalidReplyException($"Received only {receivedCount} bytes, expected {commandBytes.Length} bytes.");

        if (!receivedBytes.SequenceEqual(commandBytes))
          throw new InvalidReplyException($"Expected {BitConverter.ToString(commandBytes)}, received {BitConverter.ToString(receivedBytes)}");
      }
      catch (Exception ex)
      {
        // forgive echo errors, log them and continue
        Log?.LogError($"Echo error: {ex.Message}");
      }
      finally
      {
        receivedBytes = receivedBytes.Take(receivedCount).ToArray();
        Log?.LogTrace($"  Received echo: {BitConverter.ToString(receivedBytes)}");
      }
    }

    private string? ReceiveReply(CatMessage message, bool isSetup)
    {
      if (message.Reply == null) return null;

      // Icom CI-V is an asynchronous framed protocol. While a command is waiting for
      // its FB/FA/query reply, the radio may emit unrelated transceive notifications or
      // high-rate 27 00 scope waveform frames. Those are not command failures and must
      // be skipped until the expected FE FE ... FD frame arrives.
      if (IsCivPattern(message.Reply))
        return ReceiveCivReply(message, isSetup);

      int replyLength = message.Reply.Length;
      int badReplyLength = CommandSet!.BadReply?.Length ?? 0;

      byte[] receivedBytes = new byte[replyLength];
      int receivedByteCount = 0;

      try
      {
        // try to read bad reply first
        if (CommandSet!.BadReply != null && badReplyLength <= replyLength)
        {
          receivedByteCount = ReceiveBytes(receivedBytes, 0, badReplyLength);
          if (receivedByteCount < badReplyLength)
            throw new TimeoutException($"Received {receivedByteCount} bytes, expected at least {badReplyLength} bytes.");

          byte[] possibleBadReply = receivedBytes.Take(badReplyLength).ToArray();

          if (BytesMatch(possibleBadReply, CommandSet.BadReply))
            throw new InvalidReplyException($"Command rejected by the radio");
        }

        // read the rest of the reply
        if (receivedByteCount < replyLength)
          receivedByteCount += ReceiveBytes(receivedBytes, badReplyLength, replyLength - badReplyLength);
        if (receivedByteCount < replyLength)
          throw new TimeoutException($"Received {receivedByteCount} bytes, expected {replyLength} bytes.");

        // unexpected reply. wait 100ms for more bytes, then throw an exception
        if (!BytesMatch(receivedBytes, message.Reply))
        {
          int extraCount = 100;
          Array.Resize(ref receivedBytes, receivedByteCount + extraCount);
          ReceiveBytes(receivedBytes, receivedByteCount, extraCount, 100 /*ms*/);
          throw new InvalidReplyException($"Reply mismatch: expected {NullableBytesToString(message.Reply)}");
        }
      }
      catch (InvalidReplyException)
      {
        if (message.IgnoreError) Log?.LogWarning("  Ignoring bad reply:");
        else throw;
      }
      finally
      {
        string logMessage = $"  Bytes received: {BitConverter.ToString(receivedBytes.Take(receivedByteCount).ToArray())}";
        if (isSetup) Log?.LogInformation(logMessage); else Log?.LogTrace(logMessage);
      }

      // parse good reply
      if (message.ReplyParam == null) return null;
      int paramStart = message.ReplyParam.Start ?? Array.IndexOf(message.Reply, null)!;
      int paramLength = message.ReplyParam.Length ?? message.Reply.Count(b => b == null);

      byte[] paramBytes = receivedBytes.Skip(paramStart).Take(paramLength).ToArray();
      if (message.ReplyParam.Mask != null) ApplyMask(paramBytes, message.ReplyParam.Mask);
      return BytesToParam(message.ReplyParam, paramBytes);
    }




    private string? ReceiveCivReply(CatMessage message, bool isSetup)
    {
      const int totalTimeoutMs = 1500;
      long deadline = Environment.TickCount64 + totalTimeoutMs;
      int ignoredFrames = 0;
      int ignoredScopeFrames = 0;
      byte[]? lastUnexpected = null;

      while (Environment.TickCount64 < deadline)
      {
        int remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
        byte[]? frame = ReceiveCivFrame(remaining);
        if (frame == null) break;

        if (CommandSet!.BadReply != null &&
            BytesMatch(frame, CommandSet.BadReply))
        {
          if (message.IgnoreError)
          {
            Log?.LogDebug(
              $"  Ignoring expected CI-V command rejection: {BitConverter.ToString(frame)}");
            return null;
          }

          throw new InvalidReplyException("Command rejected by the radio");
        }

        bool hasExtendedFrequency =
          message.VariableFrequencyLength &&
          message.ReplyParam != null &&
          Icom905FrequencyFrame.MatchesSixByteReply(
            frame, message.Reply, out _);

        if (BytesMatch(frame, message.Reply) || hasExtendedFrequency)
        {
          string logMessage =
            $"  Bytes received: {BitConverter.ToString(frame)}";
          if (ignoredFrames > 0)
          {
            logMessage +=
              $" (ignored {ignoredFrames} unsolicited CI-V frame(s), " +
              $"{ignoredScopeFrames} scope)";
          }

          if (isSetup) Log?.LogInformation(logMessage);
          else Log?.LogTrace(logMessage);

          if (message.ReplyParam == null) return null;

          int paramStart =
            message.ReplyParam.Start ??
            Array.IndexOf(message.Reply, null)!;
          int paramLength =
            (message.ReplyParam.Length ??
             message.Reply.Count(b => b == null)) +
            (hasExtendedFrequency ? 1 : 0);

          byte[] paramBytes =
            frame.Skip(paramStart).Take(paramLength).ToArray();

          if (message.ReplyParam.Mask != null)
            ApplyMask(paramBytes, message.ReplyParam.Mask);

          return BytesToParam(message.ReplyParam, paramBytes);
        }

        ignoredFrames++;
        lastUnexpected = frame;

        if (IsScopeWaveformFrame(frame))
        {
          // The frame has already been delivered by ScopeTap because every byte read
          // by ReceiveCivFrame is tapped centrally.
          ignoredScopeFrames++;
          continue;
        }

        // Non-scope unsolicited CI-V frames are useful diagnostics, but they are still
        // not replies to the current command.
        Log?.LogTrace(
          $"  Ignoring unsolicited CI-V frame while waiting for reply: " +
          $"{BitConverter.ToString(frame)}");
      }

      string detail =
        lastUnexpected == null
          ? "no complete CI-V frame received"
          : $"last unrelated frame {BitConverter.ToString(lastUnexpected)}";

      Transport.ReplyTimedOut();
      throw new TimeoutException(
        $"Timed out waiting for {NullableBytesToString(message.Reply)}; " +
        $"ignored {ignoredFrames} unsolicited CI-V frame(s) " +
        $"({ignoredScopeFrames} scope), {detail}.");
    }

    private byte[]? ReceiveCivFrame(int timeoutMs)
    {
      const int maxFrameLength = 4096;
      long deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
      var frame = new List<byte>(128);
      bool sawFirstFe = false;
      bool inFrame = false;

      while (Environment.TickCount64 < deadline)
      {
        int remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
        Transport.ReadTimeout = remaining;

        int value;
        try
        {
          value = Transport.ReadByte();
        }
        catch (TimeoutException)
        {
          return null;
        }

        if (value < 0) continue;
        byte b = (byte)value;

        // All serial receive paths feed the same scope tap. This prevents a scope
        // frame from being split across "background drain" and "command reply"
        // consumers, which previously lost one or more 01..11 scope chunks.
        ScopeTap.FeedByte(b);

        if (!inFrame)
        {
          if (!sawFirstFe)
          {
            sawFirstFe = b == 0xFE;
            continue;
          }

          if (b == 0xFE)
          {
            frame.Add(0xFE);
            frame.Add(0xFE);
            inFrame = true;
            sawFirstFe = false;
            continue;
          }

          // Preserve a possible new first preamble byte.
          sawFirstFe = b == 0xFE;
          continue;
        }

        frame.Add(b);

        if (b == 0xFD)
          return frame.ToArray();

        if (frame.Count >= maxFrameLength)
        {
          Log?.LogWarning(
            $"Discarding oversized/incomplete CI-V frame ({frame.Count} bytes)");
          frame.Clear();
          inFrame = false;
          sawFirstFe = false;
        }
      }

      return null;
    }

    private static bool IsCivPattern(byte?[] bytes) =>
      bytes.Length >= 2 &&
      bytes[0] == 0xFE &&
      bytes[1] == 0xFE;

    private static bool IsScopeWaveformFrame(byte[] frame) =>
      frame.Length >= 7 &&
      frame[0] == 0xFE &&
      frame[1] == 0xFE &&
      frame[4] == 0x27 &&
      frame[5] == 0x00;


    //----------------------------------------------------------------------------------------------
    //                                    read / write
    //----------------------------------------------------------------------------------------------
    private int ReceiveBytes(byte[] buffer, int offset, int count, int timeout = 1000)
    {
      int bytesRead = 0;
      Transport.ReadTimeout = timeout;

      while (bytesRead < count)
      {
        try
        {
            int read = Transport.Read(buffer, offset + bytesRead, count - bytesRead);
            if (read == 0) break;

            ScopeTap.Feed(
              new ReadOnlySpan<byte>(buffer, offset + bytesRead, read));

            bytesRead += read;
        }
        catch (TimeoutException)
        {
            break;
        }
      }
      return bytesRead;
    }

    public void DrainAsynchronousScopeTraffic()
    {
      if (!Transport.IsOpen) return;
      // The background scope pump must not occupy the shared CAT lock for
      // up to one second while a driver returns fewer bytes than reported.
      // ScopeTap preserves incomplete CI-V frames for the next 15-ms pass.
      DumpUnexpectedBytes(10);
    }

    // Ignore bytes that arrived before the new command was sent. With IC-9700
    // scope output enabled this is normal asynchronous traffic, not an error.
    private void DumpUnexpectedBytes(int timeoutMs = 10)
    {
      int availableBytes = Transport.BytesToRead;
      if (availableBytes == 0) return;

      // A drain can begin in the middle of a 27 00 frame if the preceding bytes
      // were consumed while waiting for a CAT reply. The shared ScopeTap retains
      // that partial frame across all receive paths, so a short tail such as
      // 0E-FD or 00-FD is expected asynchronous scope traffic, not corruption.
      bool continuesBufferedFrame = ScopeTap.HasPartialFrame;

      byte[] buffer = new byte[availableBytes];
      int received = ReceiveBytes(buffer, 0, availableBytes, timeoutMs);
      if (received <= 0) return;

      // Scope waveform frames are identical in envelope across supported
      // Icom models; the radio CI-V address is model-specific.
      bool containsScope = false;
      foreach (byte address in new byte[] { 0xA2, 0xA4, 0xAC })
      {
        if (FindSequence(buffer.AsSpan(0, received),
              new byte[] { 0xFE, 0xFE, 0xE0, address, 0x27, 0x00 }) < 0)
          continue;

        containsScope = true;
        break;
      }

      if (containsScope || continuesBufferedFrame ||
          IsPartialIcomScopeHeader(buffer.AsSpan(0, received)))
      {
        Log?.LogTrace(
          $"Drained {received} byte(s) of asynchronous CI-V/scope traffic");
        return;
      }

      // RS-BA1/virtual-COM occasionally exposes idle/padding reads consisting
      // entirely of zero bytes. They are not CI-V frames and have no command
      // semantics. Treat them as transport noise rather than alarming the user.
      if (IsZeroPadding(buffer.AsSpan(0, received)))
      {
        Log?.LogTrace(
          $"Drained {received} byte(s) of zero padding from the CAT transport");
        return;
      }

      const int previewLength = 64;
      byte[] preview = buffer.Take(Math.Min(received, previewLength)).ToArray();
      string suffix = received > previewLength
        ? $" ... ({received} bytes total)"
        : string.Empty;

      Log?.LogWarning(
        $"Unexpected bytes received before command: " +
        $"{BitConverter.ToString(preview)}{suffix}");
    }

    // Serial reads may return the first 1..5 bytes of a 27 00 scope
    // frame before the rest is available. In the SO-50 log we saw
    // FE-FE-E0-A2-27 (five bytes); this is NOT a complete invalid CI-V
    // reply. The shared ScopeTap still owns frame reassembly.
    public static bool IsPartialIcomScopeHeader(ReadOnlySpan<byte> bytes)
    {
      ReadOnlySpan<byte> prefix = stackalloc byte[]
        { 0xFE, 0xFE, 0xE0, 0xA2, 0x27, 0x00 };
      if (bytes.Length == 0 || bytes.Length >= prefix.Length)
        return false;

      for (int i = 0; i < bytes.Length; i++)
      {
        if (i == 3 && bytes[i] is 0xA2 or 0xA4 or 0xAC)
          continue;
        if (bytes[i] != prefix[i])
          return false;
      }

      return true;
    }

    public static bool IsZeroPadding(ReadOnlySpan<byte> bytes)
    {
      if (bytes.Length == 0) return false;

      for (int i = 0; i < bytes.Length; i++)
        if (bytes[i] != 0)
          return false;

      return true;
    }

    private sealed class ScopeFrameTap
    {
      private const int MaximumBufferedBytes = 8192;
      private readonly Action<byte[]> Callback;
      private readonly List<byte> Buffer = new(1024);

      internal ScopeFrameTap(Action<byte[]> callback)
      {
        Callback = callback;
      }

      internal bool HasPartialFrame => Buffer.Count > 0;

      internal void FeedByte(byte value)
      {
        Buffer.Add(value);
        Parse();
      }

      internal void Feed(ReadOnlySpan<byte> bytes)
      {
        for (int i = 0; i < bytes.Length; i++)
          Buffer.Add(bytes[i]);

        Parse();
      }

      private void Parse()
      {
        while (true)
        {
          int start = FindPreamble();
          if (start < 0)
          {
            if (Buffer.Count > 0 && Buffer[^1] == 0xFE)
            {
              byte tail = Buffer[^1];
              Buffer.Clear();
              Buffer.Add(tail);
            }
            else
            {
              Buffer.Clear();
            }
            return;
          }

          if (start > 0)
            Buffer.RemoveRange(0, start);

          int end = -1;
          int nestedStart = -1;

          for (int i = 2; i < Buffer.Count; i++)
          {
            if (i + 1 < Buffer.Count &&
                Buffer[i] == 0xFE &&
                Buffer[i + 1] == 0xFE)
            {
              nestedStart = i;
              break;
            }

            if (Buffer[i] == 0xFD)
            {
              end = i;
              break;
            }
          }

          // A command/reply read can consume the tail of a scope frame that this
          // tap saw only partially. If a new FE FE arrives before FD, abandon the
          // stale partial frame and resynchronize at the newer preamble.
          if (nestedStart >= 0)
          {
            Buffer.RemoveRange(0, nestedStart);
            continue;
          }

          if (end < 0)
          {
            if (Buffer.Count > MaximumBufferedBytes)
              Buffer.Clear();
            return;
          }

          byte[] frame = Buffer.GetRange(0, end + 1).ToArray();
          Buffer.RemoveRange(0, end + 1);

          if (IsScopeWaveformFrame(frame))
            Callback(frame);
        }
      }

      private int FindPreamble()
      {
        for (int i = 0; i + 1 < Buffer.Count; i++)
          if (Buffer[i] == 0xFE && Buffer[i + 1] == 0xFE)
            return i;

        return -1;
      }
    }


    private static int FindSequence(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
      if (needle.Length == 0 || haystack.Length < needle.Length) return -1;

      for (int i = 0; i <= haystack.Length - needle.Length; i++)
        if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
          return i;

      return -1;
    }




    //----------------------------------------------------------------------------------------------
    //                                encode and decode
    //----------------------------------------------------------------------------------------------
    private byte[] ParamToBytes(ParamInfo param, string? value, int byteCount)
    {
      if (value == null) throw new ArgumentNullException(nameof(value));

      return param.Format switch
      {
        CatParamFormat.BCD_LE => EncodeBCD(param, value, byteCount).Reverse().ToArray(),
        CatParamFormat.BCD_BE => EncodeBCD(param, value, byteCount),
        CatParamFormat.Enum => EncodeEnum(param, value),
        CatParamFormat.Text => EncodeText(param, value, byteCount),
        _ => throw new ArgumentException($"Unknown param format: {param.Format}", nameof(param))
      };
    }

    private string? BytesToParam(ParamInfo param, byte[] bytes)
    {
      return param.Format switch
      {
        CatParamFormat.BCD_LE => DecodeBCD(param, bytes.Reverse().ToArray()),
        CatParamFormat.BCD_BE => DecodeBCD(param, bytes),
        CatParamFormat.Enum => DecodeEnum(param, bytes),
        CatParamFormat.Text => DecodeText(param, bytes),
        _ => throw new ArgumentException($"Unknown param format: {param.Format}", nameof(param))
      };
    }
    
    private byte[] EncodeEnum(ParamInfo param, string key)
    {
      // enums cannot have '-' in the name but some modes require it
      key = key.Replace('_', '-');

      if (!param.Values!.ContainsKey(key)) throw new ArgumentException($"Unknown enum param: {key}.", nameof(key));

      return param.Values[key];
    }

    private byte[] EncodeBCD(ParamInfo param, string value, int byteCount)
    {
      string formattedValue = FormatNumber(value, param, byteCount * 2);

      byte[] bcd = new byte[byteCount];
      for (int i = 0; i < byteCount; i++)
      {
        int highNibble = formattedValue[i * 2] - '0';
        int lowNibble = formattedValue[i * 2 + 1] - '0';
        bcd[i] = (byte)((highNibble << 4) | lowNibble);
      }

      return bcd;
    }

    private byte[] EncodeText(ParamInfo param, string value, int byteCount)
    {
      string formattedValue = FormatNumber(value, param, byteCount);
      return Encoding.ASCII.GetBytes(formattedValue);
    }

    private string DecodeEnum(ParamInfo param, byte[] bytes)
    {
      string key = param.Values!.FirstOrDefault(kv => kv.Value.SequenceEqual(bytes)).Key;
      if (key != null) return key;
      throw new ArgumentException($"Invalid enum value: {BitConverter.ToString(bytes)}", nameof(bytes));
    }

    private string DecodeBCD(ParamInfo param, byte[] bcd)
    {
      long result = 0;

      for (int i = 0; i < bcd.Length; i++)
        result = result * 100 + (bcd[i] >> 4) * 10 + (bcd[i] & 0x0F);

      if (param.Step.HasValue) result = (long)(result * param.Step.Value);

      return result.ToString();
    }

    private string DecodeText(ParamInfo param, byte[] bytes)
    {
      string stringValue = Encoding.ASCII.GetString(bytes);
      long value = long.Parse(stringValue);
      if (param.Step.HasValue) value = (long)(value * param.Step.Value);
      return value.ToString();
    }

    private static string NullableBytesToString(byte?[] bytes)
    {
      return string.Join("-", bytes.Select(b => b.HasValue ? b.Value.ToString("X2") : "xx"));
    }

    private bool BytesMatch(byte[] bytes, byte?[] mask)
    {
      if (bytes.Length != mask.Length) return false;
      for (int i = 0; i < bytes.Length; i++)
        if (mask[i] != null && bytes[i] != mask[i]) return false;
      return true;
    }

    private void ApplyMask(byte[] paramBytes, byte[] mask)
    {
      for (int i = 0; i < paramBytes.Length && i < mask.Length; i++)
        paramBytes[i] &= mask[i];
    }

    private string FormatNumber(string value, ParamInfo param, int digitCount)
    {
      if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Number cannot be null or empty.", nameof(value));
      if (!long.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out long numericValue))
        throw new ArgumentException($"Invalid nonnegative number '{value}'.", nameof(value));

      if (param.Step.HasValue)
      {
        if (!double.IsFinite(param.Step.Value) || param.Step.Value <= 0)
          throw new ArgumentException("Invalid radio command frequency step.");
        numericValue = checked((long)(numericValue / param.Step.Value));
      }

      value = numericValue.ToString($"D{digitCount}");
      if (value.Length > digitCount) throw new ArgumentException($"Number {value} has more than {digitCount} digits.");

      return value;
    }
  }
}
