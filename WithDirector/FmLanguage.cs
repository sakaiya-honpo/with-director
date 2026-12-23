using System.Text;

namespace WithDirector;

// FM's own language data (data\game_simulation\languages.fmf), read only: every text of the game under one number in each
// language. The app judges by the Japanese texts; with FM in English each English text is led back to the Japanese one of
// the same number (FmText). The file is the player's own copy, nothing of it comes with the app.
//
// Layout: 26-byte header (u32 at 9 = offset of the trailing header - 9), one zstd stream (frames of 4096 bytes) per
// entry, 9 bytes, then a zstd frame with the table of contents. A language: u32 at 8 = end of the texts - 8, records
// "01 len32 utf-8", at the end a count and (number, offset) pairs, the offset's top bit being a flag.
internal static class FmLanguage
{
    const int Head = 26;

    internal static string FileIn(string fmFolder) => Path.Combine(fmFolder, "data", "game_simulation", "languages.fmf");

    internal static List<Dictionary<uint, string>> Read(string file, params string[] languages)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new BinaryReader(stream);
        stream.Position = 9;
        stream.Position = reader.ReadUInt32() + 9 + 9;
        var contents = Contents(Unpack(reader.ReadBytes((int)(stream.Length - stream.Position))));
        return languages.Select(language =>
        {
            if (!contents.TryGetValue(language, out var place)) throw new InvalidDataException($"languages.fmf: no {language}");
            stream.Position = Head + place.Offset;
            return Texts(Unpack(reader.ReadBytes((int)place.Packed), (int)place.Size));
        }).ToList();
    }

    static byte[] Unpack(byte[] packed, int size = 0)
    {
        using var zstd = new ZstdSharp.DecompressionStream(new MemoryStream(packed));
        var plain = new MemoryStream(size);
        zstd.CopyTo(plain);
        return plain.ToArray();
    }

    static Dictionary<string, (long Offset, long Packed, long Size)> Contents(byte[] raw)
    {
        int at = 0;
        int U32() { int value = BitConverter.ToInt32(raw, at); at += 4; return value; }
        long U64() { long value = BitConverter.ToInt64(raw, at); at += 8; return value; }
        string Text() { int length = U32(); var text = Encoding.UTF8.GetString(raw, at, length); at += length; return text; }
        Text(); // the folder
        var found = new Dictionary<string, (long, long, long)>();
        for (int left = U32(); left > 0; left--)
        {
            string name = Text(), extension = Text();
            long offset = U64(), packed = U64(), size = U64();
            at += 16; // two times
            if (extension == ".ltc") found[name] = (offset, packed, size);
        }
        return found;
    }

    static Dictionary<uint, string> Texts(byte[] raw)
    {
        int end = BitConverter.ToInt32(raw, 8) + 8, count = BitConverter.ToInt32(raw, end);
        var texts = new Dictionary<uint, string>(count);
        for (int i = 0; i < count; i++)
        {
            uint number = BitConverter.ToUInt32(raw, end + 4 + 8 * i);
            int at = (int)(BitConverter.ToUInt32(raw, end + 8 + 8 * i) & 0x7FFFFFFF) + 8;
            if (at + 5 > end || raw[at] != 1) continue; // other kinds: texts by gender
            int length = BitConverter.ToInt32(raw, at + 1);
            if (length >= 0 && at + 5 + length <= end) texts[number] = Encoding.UTF8.GetString(raw, at + 5, length);
        }
        return texts;
    }
}
