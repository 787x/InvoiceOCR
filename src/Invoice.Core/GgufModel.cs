using System.Text;

namespace Invoice.Core;

public record GgufModel(string Architecture, string? Name, int? FileType, int? Layers, uint FormatVersion)
{
    public string Quantization => FileType switch
    {
        0 => "F32", 1 => "F16", 2 => "Q4_0", 3 => "Q4_1", 7 => "Q8_0", 8 => "Q5_0", 9 => "Q5_1",
        10 => "Q2_K", 11 => "Q3_K_S", 12 => "Q3_K_M", 13 => "Q3_K_L", 14 => "Q4_K_S", 15 => "Q4_K_M",
        16 => "Q5_K_S", 17 => "Q5_K_M", 18 => "Q6_K", 32 => "BF16",
        int type => $"general.file_type={type}", _ => "未声明"
    };

    public static GgufModel? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadUInt32() != 0x46554747) return null;
            uint formatVersion = reader.ReadUInt32();
            if (formatVersion is not (2 or 3)) return null;
            _ = reader.ReadUInt64(); // Tensor count
            ulong count = reader.ReadUInt64();
            string? architecture = null, name = null;
            int? fileType = null, layers = null;
            for (ulong i = 0; i < count; i++)
            {
                string key = ReadString(reader);
                uint type = reader.ReadUInt32();
                if (type == 8 && key == "general.architecture") architecture = ReadString(reader);
                else if (type == 8 && key == "general.name") name = ReadString(reader);
                else if (type == 4 && key == "general.file_type") fileType = reader.ReadInt32();
                else if (type == 4 && key.EndsWith(".block_count", StringComparison.Ordinal) &&
                    !key.StartsWith("clip.", StringComparison.Ordinal)) layers = reader.ReadInt32();
                else Skip(reader, type);
            }
            return architecture is null ? null : new(architecture, name, fileType, layers, formatVersion);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static string ReadString(BinaryReader reader)
    {
        ulong length = reader.ReadUInt64();
        if (length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position) || length > (ulong)Array.MaxLength)
            throw new InvalidDataException("GGUF 字符串长度无效。");
        return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
    }

    private static void Skip(BinaryReader reader, uint type)
    {
        var stream = reader.BaseStream;
        if (type == 8) { Advance(reader.ReadUInt64()); return; }
        if (type != 9) { Advance(Size(type)); return; }
        uint element = reader.ReadUInt32();
        ulong count = reader.ReadUInt64();
        if (element == 8)
            for (ulong i = 0; i < count; i++) Advance(reader.ReadUInt64());
        else Advance(checked(Size(element) * count));

        void Advance(ulong bytes)
        {
            if (bytes > (ulong)(stream.Length - stream.Position)) throw new InvalidDataException("GGUF 元数据长度无效。");
            stream.Seek((long)bytes, SeekOrigin.Current);
        }
    }

    private static ulong Size(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => throw new InvalidDataException("GGUF 元数据类型无效。")
    };
}
