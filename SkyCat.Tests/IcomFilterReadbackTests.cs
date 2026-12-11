using SkyCat;
using skycatd;

namespace SkyCat.Tests;

public sealed class IcomFilterReadbackTests
{
  [Theory]
  [InlineData("IC-9700",0xA2)]
  [InlineData("IC-705",0xA4)]
  [InlineData("IC-905",0xAC)]
  public void FilterReadReplyMustMatchModelAddressAndCommand(string model,byte address)
  {
    byte[] query=[0x1A,0x03];
    byte[] reply=[0xFE,0xFE,0xE0,address,0x1A,0x03,0x28,0xFD];
    Assert.True(IcomFilterReadbackCodec.Matches(model,address,query,reply));
    Assert.False(IcomFilterReadbackCodec.Matches(model,0x88,query,reply));
    Assert.False(IcomFilterReadbackCodec.Matches(model,address,[0x1A,0x06],reply));
    Assert.Equal(0,IcomFilterReadbackCodec.ValueSize(model,[0x1A,0x03,0x28]));
    Assert.Equal(model=="IC-9700"?1:0,IcomFilterReadbackCodec.ValueSize(model,[7,0xD2]));
  }

  [Fact]
  public void ExtendedFrequencyOnlyAppliesTo905()
  {
    byte[] reply=[0xFE,0xFE,0xE0,0xAC,3,0,0,0x80,0x36,0x03,1,0xFD];
    Assert.True(IcomFilterReadbackCodec.Matches("IC-905",0xAC,[3],reply));
    Assert.False(IcomFilterReadbackCodec.Matches("IC-9700",0xAC,[3],reply));
  }

  [Fact]
  public void InterpreterRejectsWriteAndReportsDisconnectedRead()
  {
    var interpreter=new CommandInterpreter(new Options { Model="IC-9700", RigFile="COM99" },null);
    Assert.Equal("RPRT -1",interpreter.Execute("U FILTER_READ 1A0328"));
    Assert.Equal("RPRT -6",interpreter.Execute("U FILTER_READ 1A03"));
  }
}
