using System.IO.Ports;

namespace SkyCat;

// The CAT parser, command lock, scope tap and PTT leases do not depend on
// a physical COM device. An authenticated network owner can supply the bytes.
public interface ICatTransport
{
  string Description { get; }
  bool IsOpen { get; }
  int BytesToRead { get; }
  int ReadTimeout { get; set; }
  // null preserves the model's configured echo behaviour.
  bool? EchoExpected { get; }
  void Open();
  void Close();
  void Write(byte[] buffer, int offset, int count);
  int Read(byte[] buffer, int offset, int count);
  int ReadByte();
  // Network transports may invalidate a grant when an ACK can arrive late.
  void ReplyTimedOut() { }
}

internal sealed class SerialCatTransport(SerialPort port) : ICatTransport
{
  public string Description => $"{port.PortName} at {port.BaudRate} baud";
  public bool IsOpen => port.IsOpen;
  public int BytesToRead => port.BytesToRead;
  public int ReadTimeout { get => port.ReadTimeout; set => port.ReadTimeout = value; }
  public bool? EchoExpected => null;
  public void Open() => port.Open();
  public void Close() => port.Close();
  public void Write(byte[] buffer, int offset, int count) => port.Write(buffer, offset, count);
  public int Read(byte[] buffer, int offset, int count) => port.Read(buffer, offset, count);
  public int ReadByte() => port.ReadByte();
}
