namespace SkyCat;

public static class IcomFilterReadbackCodec
{
  // A closed list of read-only commands. No raw CAT write extension.
  public static int ValueSize(string model, ReadOnlySpan<byte> command)
  {
    if (model is not ("IC-9700" or "IC-705" or "IC-705-wireless" or "IC-905")) return 0;
    if (command.SequenceEqual(new byte[]{0x07,0xD2})) return model=="IC-9700"?1:0;
    if (command.SequenceEqual(new byte[]{0x03})) return 5;
    if (command.SequenceEqual(new byte[]{0x04})) return 2;
    if (command.SequenceEqual(new byte[]{0x1A,0x06})) return 2;
    if (command.SequenceEqual(new byte[]{0x1A,0x03})) return 1;
    if (command.Length==2 && command[0]==0x14 && command[1] is 7 or 8 or 9) return 2;
    if (command.SequenceEqual(new byte[]{0x27,0x1C})) return 1;
    if (command.SequenceEqual(new byte[]{0x27,0x20})) return model=="IC-705" || model=="IC-705-wireless"?0:1;
    if (command.SequenceEqual(new byte[]{0x1A,0x05,0x01,0x76})) return model=="IC-705" || model=="IC-705-wireless"?1:0;
    return 0;
  }

  public static bool Matches(string model,byte address,ReadOnlySpan<byte> command,ReadOnlySpan<byte> frame)
  {
    int size=ValueSize(model,command);
    if(size==0 || frame.Length<6) return false;
    int expected=size+command.Length+5;
    bool extended=model=="IC-905" && command.Length==1 && command[0]==3 && frame.Length==expected+1;
    return (frame.Length==expected || extended) && frame[0]==0xFE && frame[1]==0xFE &&
      frame[2]==0xE0 && frame[3]==address && frame[^1]==0xFD &&
      frame.Slice(4,command.Length).SequenceEqual(command);
  }
}
