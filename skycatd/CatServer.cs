using System.Net;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Sinks.SystemConsole.Themes;
using SkyCat;

namespace skycatd
{

  public class CatServer
  {
    // log level of a message will be selected based on the port status
    private enum PortStatus { NeverOpened, WasOpen, WasClosed }

    private readonly Options options;
    private readonly CancellationTokenSource cts = new();
    private readonly ManualResetEventSlim stopped = new(false);
    private readonly Microsoft.Extensions.Logging.ILogger logger;
    private readonly TcpServer tcpServer;
    private readonly TcpServer? wsjtXTcpServer;
    private readonly TcpServer? switchTcpServer;
    private readonly TcpServer? cwTcpServer;
    private readonly ScopeStreamServer scopeStreamServer;
    private readonly CommandInterpreter commandInterpreter;
    private readonly CatCommandSender commandSender;
    private readonly ICatTransport transport;
    private readonly bool catTransportIsNativeWlan;
    private readonly object commandLock = new();
    private readonly PttLeaseManager pttLease;
    private readonly IcomCwKeyerLeaseManager? cwLease;
    private Task? ScopeDrainTask;

    private PortStatus ComStatus;
    private PortStatus TcpStatus;
    private PortStatus WsjtXTcpStatus;
    private PortStatus ScopeTcpStatus;
    private PortStatus SwitchTcpStatus;
    private PortStatus CwTcpStatus;

    /// <summary>
    /// An embedded host may inject its own logger. Do not replace the global
    /// Serilog.Log.Logger owned by the host application.
    /// </summary>
    public CatServer(Options options, Microsoft.Extensions.Logging.ILogger? hostLogger = null,
      ICatTransport? catTransport = null, bool autoWlanMod = false)
    {
      this.options = options;

      logger = hostLogger ?? CreateLogger(options);

      var version = typeof(Program).Assembly.GetName().Version;
      logger.LogInformation($"Starting CAT server: skycatd v.{version}.");

      commandInterpreter = new CommandInterpreter(options, logger, catTransport, autoWlanMod);
      commandSender = commandInterpreter.CommandSender;
      transport = commandSender.Transport;
      catTransportIsNativeWlan = catTransport != null;
      pttLease = new PttLeaseManager(commandInterpreter.Execute);

      scopeStreamServer = new ScopeStreamServer(options.ScopePort, logger);
      commandSender.ScopeFrameReceived += scopeStreamServer.Publish;

      IPAddress catListenAddress = options.AllowRemote
        ? IPAddress.Any
        : IPAddress.Loopback;

      var cwCatGate =
        new CwCatWriteGate(
          () => cwLease?.HasLease == true,
          commandInterpreter.Execute);

      tcpServer = new TcpServer(
        options.Port,
        cwCatGate.Execute,
        logger,
        catListenAddress,
        commandLock,
        serverName: "CAT",
        clientSessionFactory: () =>
        {
          var session =
            new PttCommandSession(
              cwCatGate.Execute,
              logger,
              "CAT",
              pttLease);
          return new TcpClientSession(
            session.Execute,
            session.EnsurePttOff);
        });

      // Separate loopback socket, sharing the original serial transaction lock.
      if (!options.DisableSwitchPort &&
          string.Equals(commandSender.RadioName, "IC-9700",
            StringComparison.OrdinalIgnoreCase))
        switchTcpServer = new TcpServer(
          options.SwitchPort,
          request => IcomSwitchCommands.Execute(commandSender, request),
          logger,
          IPAddress.Loopback,
          commandLock,
          serverName: "IC-9700 Remote Control Switch");

      // Dedicated loopback-only CW keyer. The session factory gives every
      // TCP client a stable ownership token so disconnect cleanup can stop
      // only the message that client started.
      if (!options.DisableCwPort && commandSender.SupportsIcomSingleOrDual)
      {
        cwLease =
          new IcomCwKeyerLeaseManager(
            commandSender,
            pttLease,
            logger);

        cwTcpServer = new TcpServer(
          options.CwPort,
          _ => "ERR INVALID",
          logger,
          IPAddress.Loopback,
          commandLock,
          serverName: "IC-9700 CW keyer",
          clientSessionFactory: () =>
          {
            var owner = new object();
            return new TcpClientSession(
              request =>
                cwLease.Execute(
                  owner,
                  request),
              () =>
                cwLease.Release(owner));
          });
      }

      if (!options.DisableWsjtXProxy)
      {
        wsjtXTcpServer = new TcpServer(
          options.WsjtXPort,
          commandInterpreter.Execute,
          logger,
          IPAddress.Loopback,
          commandLock,
          serverName: "WSJT-X proxy",
          clientSessionFactory: () =>
          {
            // Both endpoints must share one hardware PTT owner. The WSJT-X
            // facade forwards only T commands through this per-client lease.
            var lease = new PttCommandSession(
              commandInterpreter.Execute, logger, "WSJT-X", pttLease);
            var session = new WsjtXCommandInterpreter(lease.Execute, logger);
            return new TcpClientSession(
              session.Execute,
              () => { session.EnsurePttOff(); lease.EnsurePttOff(); });
          });
      }
    }

    ConsoleTheme theme = new AnsiConsoleTheme(new Dictionary<ConsoleThemeStyle, string>
    {
      [ConsoleThemeStyle.LevelFatal] = "\x1b[41m\x1b[37m", // white on red background
      [ConsoleThemeStyle.LevelError] = "\x1b[1;31m",       // red
      [ConsoleThemeStyle.LevelWarning] = "\x1b[1;33m",     // yellow
      [ConsoleThemeStyle.LevelInformation] = "\x1b[1;32m", // green
      [ConsoleThemeStyle.LevelDebug] = "\x1b[1;37m",       // white
      [ConsoleThemeStyle.LevelVerbose] = "\x1b[37m",       // gray
      [ConsoleThemeStyle.Text] = "\x1b[37m",               // gray
    });

    private Microsoft.Extensions.Logging.ILogger CreateLogger(Options options)
    {
      var loggerConfig = new LoggerConfiguration()
        .MinimumLevel.Is(options.LogLevel)
        .WriteTo.Console(
            outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
            theme: theme
        );

      if (options.FileLog)
      {
        string logFilePath = $"Logs\\skycatd_{DateTime.Now:yyyy-MM-dd_HHmmss}.log";

        loggerConfig = loggerConfig.WriteTo.File(
            logFilePath,
            outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
            rollingInterval: RollingInterval.Infinite,
            shared: true
        );

        Console.WriteLine($"Log file created at: {Path.GetFullPath(logFilePath)}\n");
      }

      Log.Logger = loggerConfig.CreateLogger();
      var loggerFactory = new Serilog.Extensions.Logging.SerilogLoggerFactory(Log.Logger);
      return loggerFactory.CreateLogger(typeof(CatServer).FullName ?? nameof(CatServer));
    }

    private void SleepWithCancellation(int totalMilliseconds)
    {
      const int interval = 100;
      int elapsed = 0;

      while (elapsed < totalMilliseconds && !cts.Token.IsCancellationRequested)
      {
        Thread.Sleep(interval);
        elapsed += interval;
      }
    }

    private async Task DrainScopeTrafficLoop()
    {
      while (!cts.Token.IsCancellationRequested)
      {
        try
        {
          if (transport.IsOpen)
          {
            // The radio can keep emitting asynchronous 27 00 scope frames after
            // the last TCP/4535 client disconnects. Continue draining the serial
            // transport so stale waveform data cannot accumulate ahead of the
            // next synchronous CAT reply.
            // Scope draining is background work. Do not queue behind or
            // compete with PTT, Doppler and explicit rigctl transactions.
            // The native serial buffer retains bytes until the next pass.
            if (transport.BytesToRead > 0 && Monitor.TryEnter(commandLock))
            {
              try
              {
                if (transport.IsOpen && transport.BytesToRead > 0)
                  commandSender.DrainAsynchronousScopeTraffic();
              }
              finally
              {
                Monitor.Exit(commandLock);
              }
            }

            await Task.Delay(
              scopeStreamServer.HasClients ? 15 : 50,
              cts.Token);
          }
          else
          {
            await Task.Delay(100, cts.Token);
          }
        }
        catch (OperationCanceledException)
        {
          break;
        }
        catch (Exception ex)
        {
          logger.LogDebug($"Scope traffic drain paused after error: {ex.Message}");
          try { await Task.Delay(100, cts.Token); }
          catch (OperationCanceledException) { break; }
        }
      }
    }

    public void Run()
    {
      ScopeDrainTask ??= Task.Run(DrainScopeTrafficLoop);

      while (!cts.Token.IsCancellationRequested)
      {
        if (!transport.IsOpen)
          // try to open com port
          try
          {
            if (ComStatus == PortStatus.WasOpen)
            {
              logger.LogWarning("CAT transport closed unexpectedly. Reopening.");
              // Disconnect clients before recovering the grant; do not carry an
              // old command or PTT lease across an authenticated session change.
              tcpServer.Stop();
              wsjtXTcpServer?.Stop();
              switchTcpServer?.Stop();
              cwTcpServer?.Stop();
              scopeStreamServer.Stop();
            }
            else if (ComStatus == PortStatus.NeverOpened) logger.LogInformation($"Opening CAT transport {transport.Description}...");
            else logger.LogTrace("Opening CAT transport...");

            transport.Open();
            ComStatus = PortStatus.WasOpen;
            Thread.Sleep(300);

            logger.LogInformation("CAT transport opened.");
            lock (commandLock)
            {
              // Recover uncertain TX state before accepting any new control
              // client. CW STOP is attempted before CAT PTT can be leased.
              cwLease?.RetryUncertainRelease();
              pttLease.RetryUncertainRelease();
              if (catTransportIsNativeWlan && commandSender.IsIc705)
              {
                commandSender.WriteIcomScope(0x10, 1);
                commandSender.WriteIcomScope(0x11, 1);
              }
            }
          }
          catch (Exception ex)
          {
            if (catTransportIsNativeWlan && transport.IsOpen) transport.Close();
            string message = $"Failed to open CAT transport: {ex.Message} Will retry.";
            if (ComStatus == PortStatus.WasClosed) logger.LogTrace(message); else logger.LogWarning(message);
            tcpServer.Stop();
            wsjtXTcpServer?.Stop();
            switchTcpServer?.Stop();
            cwTcpServer?.Stop();
            scopeStreamServer.Stop();
            ComStatus = PortStatus.WasClosed;
            TcpStatus = PortStatus.WasClosed;
            WsjtXTcpStatus = PortStatus.WasClosed;
            ScopeTcpStatus = PortStatus.WasClosed;
            SwitchTcpStatus = PortStatus.WasClosed;
            CwTcpStatus = PortStatus.WasClosed;
          }

        // if com is open, try to start the main SkyCAT TCP server
        if (transport.IsOpen && !tcpServer.IsListening())
          try
          {
            if (TcpStatus == PortStatus.WasOpen) logger.LogInformation("CAT TCP server stopped unexpectedly. Restarting.");
            tcpServer.Start();
            TcpStatus = PortStatus.WasOpen;
            string host = options.AllowRemote ? "0.0.0.0" : "127.0.0.1";
            logger.LogInformation($"CAT TCP server started on {host}:{options.Port}.");
          }
          catch (Exception ex)
          {
            string message = $"Failed to start CAT TCP server: {ex.Message} Will retry.";
            if (TcpStatus == PortStatus.WasClosed) logger.LogTrace(message); else logger.LogWarning(message);
            TcpStatus = PortStatus.WasClosed;
          }

        // WSJT-X compatibility is intentionally loopback-only.
        if (transport.IsOpen && wsjtXTcpServer != null && !wsjtXTcpServer.IsListening())
          try
          {
            if (WsjtXTcpStatus == PortStatus.WasOpen) logger.LogInformation("WSJT-X proxy stopped unexpectedly. Restarting.");
            wsjtXTcpServer.Start();
            WsjtXTcpStatus = PortStatus.WasOpen;
            logger.LogInformation($"WSJT-X proxy started on 127.0.0.1:{options.WsjtXPort}.");
          }
          catch (Exception ex)
          {
            string message = $"Failed to start WSJT-X proxy: {ex.Message} Will retry.";
            if (WsjtXTcpStatus == PortStatus.WasClosed) logger.LogTrace(message); else logger.LogWarning(message);
            WsjtXTcpStatus = PortStatus.WasClosed;
          }

        // Only auxiliary settings: this endpoint cannot select VFO/PTT or retune.
        if (transport.IsOpen && switchTcpServer != null && !switchTcpServer.IsListening())
          try
          {
            switchTcpServer.Start();
            SwitchTcpStatus = PortStatus.WasOpen;
            logger.LogInformation(
              $"IC-9700 auxiliary Switch server started on 127.0.0.1:{options.SwitchPort}.");
          }
          catch (Exception ex)
          {
            if (SwitchTcpStatus != PortStatus.WasClosed)
              logger.LogWarning($"Switch TCP listener error: {ex.Message}");
            SwitchTcpStatus = PortStatus.WasClosed;
          }

        // Command 17 CW is isolated from normal CAT/PTT on a dedicated,
        // loopback-only endpoint. Every request still uses commandLock.
        if (transport.IsOpen && cwTcpServer != null && !cwTcpServer.IsListening())
          try
          {
            cwTcpServer.Start();
            CwTcpStatus = PortStatus.WasOpen;
            logger.LogInformation(
              $"IC-9700 CW keyer started on 127.0.0.1:{options.CwPort}.");
          }
          catch (Exception ex)
          {
            if (CwTcpStatus != PortStatus.WasClosed)
              logger.LogWarning($"CW keyer TCP listener error: {ex.Message}");
            CwTcpStatus = PortStatus.WasClosed;
          }

        // Native IC-9700 scope frames are exported separately so scope traffic can
        // never corrupt the line-oriented CAT/rigctl protocol.
        if (transport.IsOpen && !scopeStreamServer.IsListening())
          try
          {
            if (ScopeTcpStatus == PortStatus.WasOpen) logger.LogInformation("Scope stream server stopped unexpectedly. Restarting.");
            scopeStreamServer.Start();
            ScopeTcpStatus = PortStatus.WasOpen;
            logger.LogInformation($"Scope stream server started on 127.0.0.1:{options.ScopePort}.");
          }
          catch (Exception ex)
          {
            string message = $"Failed to start scope stream server: {ex.Message} Will retry.";
            if (ScopeTcpStatus == PortStatus.WasClosed) logger.LogTrace(message); else logger.LogWarning(message);
            ScopeTcpStatus = PortStatus.WasClosed;
          }

        SleepWithCancellation(2000);
      }

      // Stop accepting/reading control clients before touching radio state.
      // Then release any CAT PTT asserted through either the WSJT-X proxy or the
      // main SkyCAT command endpoint while the serial port is still available.
      wsjtXTcpServer?.Stop();
      cwTcpServer?.Stop();
      switchTcpServer?.Stop();
      tcpServer.Stop();

      // TcpServer disconnect callbacks have already attempted owner-specific
      // cleanup. Make one final serialized STOP attempt before closing CI-V.
      lock (commandLock)
        cwLease?.RetryUncertainRelease();

      ReleasePttBeforeShutdown();

      // Restore Icom setup state only AFTER per-client PTT/CW cleanup.
      // This is intentionally done at full-server shutdown or explicit mode
      // switch, NOT whenever one of the multiple CAT/WSJT-X/CW clients leaves.
      lock(commandLock)
        commandInterpreter.Teardown();

      scopeStreamServer.Stop();
      commandSender.ScopeFrameReceived -= scopeStreamServer.Publish;
      if (transport.IsOpen) transport.Close();

      if (ScopeDrainTask != null)
      {
        try { ScopeDrainTask.Wait(500); }
        catch (AggregateException) { }
      }

      logger.LogInformation("CatServer shutting down.");
      stopped.Set();
    }

    public bool WaitUntilStopped(int timeoutMs) =>
      stopped.Wait(timeoutMs);

    private void ReleasePttBeforeShutdown()
    {
      if (!transport.IsOpen) return;

      lock (commandLock)
      {
        // Per-client CAT/WSJT-X ownership has already been released by
        // TcpServer.Stop(). This is the final sender-level safety net for a
        // timed-out or otherwise ambiguous PTT-ON attempt.
        if (!commandSender.PttMayBeOwnedByCommand)
          return;

        try
        {
          // Call the sender directly rather than availability-gating on the last
          // observed RX/TX state. A timed-out PTT-ON may have keyed the radio
          // before Transmitting was updated.
          commandSender.SendCommand(CatCommand.write_ptt_off);
          logger.LogInformation("Released SkyCAT-owned PTT before serial-port shutdown.");
        }
        catch (Exception ex)
        {
          logger.LogWarning(
            $"Failed to release CAT PTT before serial-port shutdown: {ex.Message}");
        }
      }
    }

    public void Stop()
    {
      cts.Cancel();
    }
  }
}
