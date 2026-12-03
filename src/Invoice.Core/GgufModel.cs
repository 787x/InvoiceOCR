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

    public static GgufModel? Read(string path, CancellationToken token = default)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            token.ThrowIfCancellationRequested();
            if (reader.ReadUInt32() != 0x46554747) return null;
            uint formatVersion = reader.ReadUInt32();
            if (formatVersion is not (2 or 3)) return null;
            _ = reader.ReadUInt64(); // Tensor count
            ulong count = reader.ReadUInt64();
            string? architecture = null, name = null;
            int? fileType = null;
            var layers = new Dictionary<string, int>();
            // Discovery examines metadata only. Seeking over data does not consume the read budget.
            int remaining = 8 * 1024 * 1024;
            for (ulong i = 0; i < count && remaining >= 16; i++)
            {
                token.ThrowIfCancellationRequested();
                string key = ReadString(256);
                uint type = reader.ReadUInt32();
                remaining -= sizeof(uint);
                if (type == 8 && key == "general.architecture") architecture = ReadString(256);
                else if (type == 8 && key == "general.name") name = ReadString(4096);
                else if (type == 4 && key == "general.file_type") fileType = ReadInt();
                else if (type == 4 && key.EndsWith(".block_count", StringComparison.Ordinal))
                    layers[key[..^".block_count".Length]] = ReadInt();
                else if (!Skip(type)) break;

                if (architecture is not null && name is not null && fileType is not null &&
                    (architecture == "clip" || layers.ContainsKey(architecture))) break;
            }
            return architecture is null or "" ? null : new(architecture, name, fileType,
                layers.TryGetValue(architecture, out int layerCount) ? layerCount : null, formatVersion);

            int ReadInt()
            {
                remaining -= sizeof(int);
                return reader.ReadInt32();
            }

            ulong ReadLength()
            {
                remaining -= sizeof(ulong);
                return reader.ReadUInt64();
            }

            string ReadString(int displayLimit)
            {
                ulong length = ReadLength();
                if (length <= (ulong)Math.Min(displayLimit, Math.Max(0, remaining)))
                {
                    remaining -= (int)length;
                    return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
                }
                Advance(length);
                return "";
            }

            bool Skip(uint type)
            {
                if (type == 8) { Advance(ReadLength()); return true; }
                if (type != 9) { Advance(Size(type)); return true; }
                uint element = reader.ReadUInt32();
                remaining -= sizeof(uint);
                ulong elements = ReadLength();
                if (element != 8) { Advance(checked(Size(element) * elements)); return true; }
                if (elements > (ulong)(Math.Max(0, remaining) / sizeof(ulong))) return false;
                for (ulong i = 0; i < elements; i++)
                {
                    if (i % 256 == 0) token.ThrowIfCancellationRequested();
                    Advance(ReadLength());
                }
                return true;
            }

            void Advance(ulong bytes)
            {
                if (bytes > (ulong)(stream.Length - stream.Position)) throw new InvalidDataException("GGUF 元数据长度无效。");
                stream.Seek((long)bytes, SeekOrigin.Current);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            return null;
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
