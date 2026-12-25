using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HighTorqueMotorPlugin.Protocol;

/// <summary>
/// Hierarchical parameter/telemetry tree model matching ht_motor_debug_pro tree.py.
/// </summary>
public sealed class MotorTreeNode
{
    public MotorTreeNode(string name, string fullPath, MotorTreeType varType, int count = 1, bool editable = false)
    {
        Name = name;
        FullPath = fullPath;
        VarType = varType;
        Count = Math.Max(1, count);
        IsEditable = editable;
    }

    public string Name { get; }
    public string FullPath { get; }
    public MotorTreeType VarType { get; }
    public int Count { get; }
    public bool IsEditable { get; }
    public object? Value { get; set; }
    public List<object?>? ArrayValues { get; set; }
    public List<MotorTreeNode> Children { get; } = [];

    public bool IsStruct => VarType == MotorTreeType.Struct;
    public bool IsLeaf => !IsStruct;
    public bool IsArray => IsLeaf && Count > 1;

    public int ElementByteSize => GetTypeByteSize(VarType);
    public int TotalDataLength => IsStruct
        ? Children.Sum(c => c.TotalDataLength)
        : ElementByteSize * Count;

    public static int GetTypeByteSize(MotorTreeType type) => type switch
    {
        MotorTreeType.Bool or MotorTreeType.Int8 or MotorTreeType.UInt8 => 1,
        MotorTreeType.Int16 or MotorTreeType.UInt16 => 2,
        MotorTreeType.Int32 or MotorTreeType.UInt32 or MotorTreeType.Float => 4,
        MotorTreeType.Int64 or MotorTreeType.UInt64 or MotorTreeType.Double => 8,
        MotorTreeType.String => 1, // String stores char bytes when Count > 1
        _ => 0
    };

    public static string TypeName(MotorTreeType type) => type switch
    {
        MotorTreeType.Bool => "bool",
        MotorTreeType.Int8 => "int8",
        MotorTreeType.Int16 => "int16",
        MotorTreeType.Int32 => "int32",
        MotorTreeType.Int64 => "int64",
        MotorTreeType.UInt8 => "uint8",
        MotorTreeType.UInt16 => "uint16",
        MotorTreeType.UInt32 => "uint32",
        MotorTreeType.UInt64 => "uint64",
        MotorTreeType.Float => "float",
        MotorTreeType.Double => "double",
        MotorTreeType.String => "string",
        MotorTreeType.Struct => "struct",
        MotorTreeType.Null => "null",
        _ => "error"
    };

    public IEnumerable<MotorTreeNode> EnumerateLeaves()
    {
        if (IsLeaf)
        {
            yield return this;
            yield break;
        }
        foreach (var child in Children)
        {
            foreach (var leaf in child.EnumerateLeaves())
                yield return leaf;
        }
    }

    public MotorTreeNode? FindByPath(string fullPath)
    {
        if (string.Equals(FullPath, fullPath, StringComparison.Ordinal))
            return this;
        foreach (var child in Children)
        {
            var found = child.FindByPath(fullPath);
            if (found is not null)
                return found;
        }
        return null;
    }

    public void SetValueFromString(string raw)
    {
        var text = raw.Trim();
        Value = ParseScalar(VarType, text);
    }

    public string FormatValue(bool hex = false)
    {
        if (IsStruct)
            return $"({Children.Count})";

        if (VarType == MotorTreeType.String)
            return Value?.ToString() ?? string.Empty;

        if (IsArray && ArrayValues is not null)
            return "[" + string.Join(", ", ArrayValues.Select(v => FormatScalar(v, VarType, hex))) + "]";

        return FormatScalar(Value, VarType, hex);
    }

    private static string FormatScalar(object? value, MotorTreeType type, bool hex)
    {
        if (value is null) return "-";
        if (type == MotorTreeType.Bool)
            return value is true ? "true" : "false";
        if (type == MotorTreeType.Float && value is float f)
            return float.IsFinite(f) ? f.ToString("G6", CultureInfo.InvariantCulture) : f.ToString(CultureInfo.InvariantCulture);
        if (type == MotorTreeType.Double && value is double d)
            return double.IsFinite(d) ? d.ToString("G8", CultureInfo.InvariantCulture) : d.ToString(CultureInfo.InvariantCulture);
        if (hex)
        {
            return value switch
            {
                sbyte v => $"0x{unchecked((byte)v):X2}",
                byte v => $"0x{v:X2}",
                short v => $"0x{unchecked((ushort)v):X4}",
                ushort v => $"0x{v:X4}",
                int v => $"0x{unchecked((uint)v):X8}",
                uint v => $"0x{v:X8}",
                long v => $"0x{unchecked((ulong)v):X16}",
                ulong v => $"0x{v:X16}",
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "-"
            };
        }
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "-";
    }

    public static object ParseScalar(MotorTreeType type, string text) => type switch
    {
        MotorTreeType.Bool => text.Equals("true", StringComparison.OrdinalIgnoreCase)
                              || text == "1"
                              || text.Equals("yes", StringComparison.OrdinalIgnoreCase),
        MotorTreeType.Int8 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? unchecked((sbyte)Convert.ToByte(text[2..], 16))
            : sbyte.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.UInt8 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToByte(text[2..], 16)
            : byte.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.Int16 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? unchecked((short)Convert.ToUInt16(text[2..], 16))
            : short.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.UInt16 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToUInt16(text[2..], 16)
            : ushort.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.Int32 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? unchecked((int)Convert.ToUInt32(text[2..], 16))
            : int.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.UInt32 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToUInt32(text[2..], 16)
            : uint.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.Int64 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? unchecked((long)Convert.ToUInt64(text[2..], 16))
            : long.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.UInt64 => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToUInt64(text[2..], 16)
            : ulong.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.Float => float.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.Double => double.Parse(text, CultureInfo.InvariantCulture),
        MotorTreeType.String => text,
        _ => text
    };

    /// <summary>
    /// Populates node values from a raw little-endian binary stream using DFS traversal,
    /// matching ht_motor_debug_pro tree.py _traverse_and_assign.
    /// </summary>
    public static int PopulateFromBinary(MotorTreeNode node, ReadOnlySpan<byte> raw)
    {
        var cursor = 0;
        TraverseAndAssign(node, raw, ref cursor);
        return cursor;
    }

    /// <summary>
    /// Populates an array leaf node slice starting at startIndex.
    /// </summary>
    public static int PopulateArraySlice(MotorTreeNode node, ReadOnlySpan<byte> raw, int startIndex, int count)
    {
        if (node.VarType == MotorTreeType.String)
        {
            var zero = raw.IndexOf((byte)0);
            var slice = zero >= 0 ? raw[..zero] : raw;
            node.Value = Encoding.Latin1.GetString(slice);
            return raw.Length;
        }

        node.ArrayValues ??= Enumerable.Repeat<object?>(null, node.Count).ToList();
        var elemSize = node.ElementByteSize;
        var cursor = 0;
        for (var i = 0; i < count && startIndex + i < node.Count; i++)
        {
            if (cursor + elemSize > raw.Length)
                break;
            node.ArrayValues[startIndex + i] = ReadOne(node.VarType, raw.Slice(cursor, elemSize));
            cursor += elemSize;
        }
        return cursor;
    }

    private static void TraverseAndAssign(MotorTreeNode node, ReadOnlySpan<byte> raw, ref int cursor)
    {
        if (node.IsStruct)
        {
            foreach (var child in node.Children)
                TraverseAndAssign(child, raw, ref cursor);
            return;
        }

        if (node.VarType == MotorTreeType.String)
        {
            if (node.Count > 1)
            {
                var len = Math.Min(node.Count, Math.Max(0, raw.Length - cursor));
                var slice = raw.Slice(cursor, len);
                var zero = slice.IndexOf((byte)0);
                node.Value = Encoding.Latin1.GetString(zero >= 0 ? slice[..zero] : slice);
                cursor += node.Count;
            }
            else
            {
                var remaining = raw[cursor..];
                var zero = remaining.IndexOf((byte)0);
                if (zero >= 0)
                {
                    node.Value = Encoding.Latin1.GetString(remaining[..zero]);
                    cursor += zero + 1;
                }
                else
                {
                    node.Value = Encoding.Latin1.GetString(remaining);
                    cursor = raw.Length;
                }
            }
            return;
        }

        var elemSize = node.ElementByteSize;
        if (elemSize <= 0)
            return;

        if (node.Count == 1)
        {
            if (cursor + elemSize > raw.Length)
                return;
            node.Value = ReadOne(node.VarType, raw.Slice(cursor, elemSize));
            cursor += elemSize;
        }
        else
        {
            node.ArrayValues ??= new List<object?>(node.Count);
            node.ArrayValues.Clear();
            for (var i = 0; i < node.Count; i++)
            {
                if (cursor + elemSize > raw.Length)
                    break;
                node.ArrayValues.Add(ReadOne(node.VarType, raw.Slice(cursor, elemSize)));
                cursor += elemSize;
            }
        }
    }

    private static object ReadOne(MotorTreeType type, ReadOnlySpan<byte> slice) => type switch
    {
        MotorTreeType.Bool => slice[0] != 0,
        MotorTreeType.Int8 => unchecked((sbyte)slice[0]),
        MotorTreeType.UInt8 => slice[0],
        MotorTreeType.Int16 => BinaryPrimitives.ReadInt16LittleEndian(slice),
        MotorTreeType.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(slice),
        MotorTreeType.Int32 => BinaryPrimitives.ReadInt32LittleEndian(slice),
        MotorTreeType.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(slice),
        MotorTreeType.Int64 => BinaryPrimitives.ReadInt64LittleEndian(slice),
        MotorTreeType.UInt64 => BinaryPrimitives.ReadUInt64LittleEndian(slice),
        MotorTreeType.Float => BinaryPrimitives.ReadSingleLittleEndian(slice),
        MotorTreeType.Double => BinaryPrimitives.ReadDoubleLittleEndian(slice),
        _ => slice[0]
    };

    public Dictionary<string, object?> ToDictionary()
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var child in Children)
        {
            if (child.IsStruct)
            {
                dict[child.Name] = child.ToDictionary();
            }
            else if (child.IsArray && child.ArrayValues is not null)
            {
                dict[child.Name] = child.ArrayValues.Select(JsonSafe).ToList();
            }
            else
            {
                dict[child.Name] = JsonSafe(child.Value);
            }
        }
        return dict;
    }

    private static object? JsonSafe(object? value) => value switch
    {
        float f when !float.IsFinite(f) => float.IsNaN(f) ? "nan" : (f > 0 ? "inf" : "-inf"),
        double d when !double.IsFinite(d) => double.IsNaN(d) ? "nan" : (d > 0 ? "inf" : "-inf"),
        _ => value
    };

    /// <summary>
    /// Strips an echoed command prefix (e.g. "name ", "type ", "num ", "data_g ", "data_gg ", "data_s ")
    /// from the beginning of a motor CMD reply without touching binary data that merely contains 0x20.
    /// </summary>
    public static ReadOnlySpan<byte> StripCommandPrefix(ReadOnlySpan<byte> raw, string commandVerb)
    {
        var prefixLen = commandVerb.Length + 1;
        if (raw.Length < prefixLen || raw[commandVerb.Length] != (byte)' ')
            return raw;

        for (var i = 0; i < commandVerb.Length; i++)
        {
            if (raw[i] != (byte)commandVerb[i])
                return raw;
        }
        return raw[prefixLen..];
    }

    /// <summary>
    /// Parses child node metadata returned by "name &lt;path&gt;", "type &lt;path&gt;", and "num &lt;path&gt;".
    /// Matches ht_motor_debug_pro motor_tools.py:
    ///   - name: "name " + space-separated ASCII names
    ///   - type: "type " + 1 raw byte per child (MotorTreeType)
    ///   - num : "num "  + 2 raw little-endian bytes (ushort / &lt;H) per child
    /// Falls back to ASCII decimal tokens only if binary length does not match names.Length
    /// and ASCII parsing produces exactly names.Length valid integer values.
    /// </summary>
    public static List<(string Name, MotorTreeType Type, int Count)> ParseChildMetadata(
        ReadOnlySpan<byte> nameRaw,
        ReadOnlySpan<byte> typeRaw,
        ReadOnlySpan<byte> numRaw)
    {
        var namePayload = StripCommandPrefix(nameRaw, "name");
        var typePayload = StripCommandPrefix(typeRaw, "type");
        var numPayload = StripCommandPrefix(numRaw, "num");

        var names = Encoding.Latin1.GetString(namePayload)
            .Split([' ', '\t', '\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries);

        var result = new List<(string Name, MotorTreeType Type, int Count)>(names.Length);
        if (names.Length == 0)
            return result;

        // Decode types: prefer binary (1 byte per child), fall back to ASCII decimal if needed.
        MotorTreeType[]? types = null;
        if (typePayload.Length == names.Length)
        {
            types = new MotorTreeType[names.Length];
            for (var i = 0; i < names.Length; i++)
                types[i] = (MotorTreeType)typePayload[i];
        }
        else if (TryParseAsciiBytes(typePayload, names.Length, out var asciiTypes))
        {
            types = asciiTypes.Select(b => (MotorTreeType)b).ToArray();
        }
        else if (typePayload.Length > 0)
        {
            types = new MotorTreeType[typePayload.Length];
            for (var i = 0; i < typePayload.Length; i++)
                types[i] = (MotorTreeType)typePayload[i];
        }

        // Decode counts: prefer binary (<H, 2 bytes LE per child), fall back to ASCII decimal if needed.
        int[]? counts = null;
        if (numPayload.Length == names.Length * 2)
        {
            counts = new int[names.Length];
            for (var i = 0; i < names.Length; i++)
                counts[i] = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(numPayload.Slice(i * 2, 2)));
        }
        else if (TryParseAsciiUInt16s(numPayload, names.Length, out var asciiCounts))
        {
            counts = asciiCounts.Select(c => Math.Max(1, (int)c)).ToArray();
        }
        else if (numPayload.Length >= 2)
        {
            var n = numPayload.Length / 2;
            counts = new int[n];
            for (var i = 0; i < n; i++)
                counts[i] = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(numPayload.Slice(i * 2, 2)));
        }

        if (types is null || counts is null)
            return result;

        var count = Math.Min(names.Length, Math.Min(types.Length, counts.Length));
        for (var i = 0; i < count; i++)
            result.Add((names[i], types[i], counts[i]));

        return result;
    }

    private static bool TryParseAsciiBytes(ReadOnlySpan<byte> payload, int expectedCount, out byte[] values)
    {
        values = [];
        var tokens = Encoding.Latin1.GetString(payload)
            .Split([' ', '\t', '\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != expectedCount)
            return false;
        var arr = new byte[expectedCount];
        for (var i = 0; i < expectedCount; i++)
        {
            if (!byte.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out arr[i]))
                return false;
        }
        values = arr;
        return true;
    }

    private static bool TryParseAsciiUInt16s(ReadOnlySpan<byte> payload, int expectedCount, out ushort[] values)
    {
        values = [];
        var tokens = Encoding.Latin1.GetString(payload)
            .Split([' ', '\t', '\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != expectedCount)
            return false;
        var arr = new ushort[expectedCount];
        for (var i = 0; i < expectedCount; i++)
        {
            if (!ushort.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out arr[i]))
                return false;
        }
        values = arr;
        return true;
    }

    public static string ExportJson(MotorTreeNode? conf, MotorTreeNode? tel)
    {
        var root = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (conf is not null)
            root["config"] = conf.ToDictionary();
        if (tel is not null)
            root["status"] = tel.ToDictionary();

        return JsonSerializer.Serialize(root, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }

    /// <summary>
    /// Flattens a JSON file produced by ExportJson or ht_motor_debug_pro (--record)
    /// into (fullPath, stringValue) pairs under "conf.*".
    /// </summary>
    public static List<(string Path, string Value)> ParseConfigJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("config", out var configEl) || configEl.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("JSON file is missing a top-level \"config\" object.");

        var results = new List<(string Path, string Value)>();
        Flatten("conf", configEl, results);
        return results;
    }

    private static void Flatten(string prefix, JsonElement element, List<(string Path, string Value)> output)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                    Flatten($"{prefix}.{prop.Name}", prop.Value, output);
                break;
            case JsonValueKind.Array:
            {
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    output.Add(($"{prefix}[{idx}]", ElementToString(item)));
                    idx++;
                }
                break;
            }
            default:
                output.Add((prefix, ElementToString(element)));
                break;
        }
    }

    private static string ElementToString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.String => el.GetString() ?? string.Empty,
        JsonValueKind.Number => el.GetRawText(),
        _ => el.GetRawText()
    };
}
