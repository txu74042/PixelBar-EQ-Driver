namespace PixelBar.Driver.Hid;

/// <summary>One parsed HID report descriptor item (short item form).</summary>
public sealed record HidItem(byte Prefix, int Type, int Tag, uint Value, byte[] Data)
{
    public string TypeName => Type switch
    {
        0 => "Main",
        1 => "Global",
        2 => "Local",
        _ => "Reserved"
    };

    public string MainName => Tag switch
    {
        0x8 => "Input",
        0x9 => "Output",
        0xA => "Collection",
        0xB => "Feature",
        0xC => "EndCollection",
        _ => $"Main{Tag:X}"
    };

    public string GlobalName => Tag switch
    {
        0x0 => "UsagePage",
        0x1 => "LogicalMinimum",
        0x2 => "LogicalMaximum",
        0x3 => "PhysicalMinimum",
        0x4 => "PhysicalMaximum",
        0x5 => "UnitExponent",
        0x6 => "Unit",
        0x7 => "ReportSize",
        0x8 => "ReportID",
        0x9 => "ReportCount",
        0xA => "Push",
        0xB => "Pop",
        _ => $"Global{Tag:X}"
    };

    public string LocalName => Tag switch
    {
        0x0 => "Usage",
        0x1 => "UsageMinimum",
        0x2 => "UsageMaximum",
        0x3 => "DesignatorIndex",
        0x4 => "DesignatorMinimum",
        0x5 => "DesignatorMaximum",
        0x6 => "StringIndex",
        0x7 => "StringMinimum",
        0x8 => "StringMaximum",
        0xA => "Delimiter",
        _ => $"Local{Tag:X}"
    };

    public string Name => TypeName switch
    {
        "Main" => MainName,
        "Global" => GlobalName,
        _ => LocalName
    };

    public int SignedValue => Value switch
    {
        _ => Data.Length switch
        {
            1 => (sbyte)Data[0],
            2 => BitConverter.ToInt16(Data),
            4 => BitConverter.ToInt32(Data),
            _ => (int)Value
        }
    };

    public override string ToString() => $"{TypeName,-6} {Name,-16} 0x{Value:X} ({Value})";
}

/// <summary>A single Input/Output/Feature main item with resolved global state.</summary>
public sealed record HidReportField(
    string Kind,
    byte ReportId,
    ushort UsagePage,
    uint UsageMinimum,
    uint UsageMaximum,
    int ReportCount,
    int ReportSize,
    int LogicalMinimum,
    int LogicalMaximum,
    int BitOffset,
    int ByteOffset,
    int ByteLength,
    uint Flags,
    IReadOnlyList<uint> Usages)
{
    public bool IsConstant => (Flags & 0x01) != 0;
    public bool IsVariable => (Flags & 0x02) != 0;
    public bool IsBufferedBytes => (Flags & 0x100) != 0;
    public bool IsRelative => (Flags & 0x04) != 0;

    /// <summary>Rough diagnostic: bit-packed vendor data usually has a wide logical/physical range.</summary>
    public string Describe()
    {
        var kind = IsConstant ? "const" : IsVariable ? "var" : "array";
        return $"{Kind} id={ReportId} page=0x{UsagePage:X2} range=0x{UsageMinimum:X}-0x{UsageMaximum:X} "
             + $"count={ReportCount} size={ReportSize} bits @bit{BitOffset} (byte {ByteOffset}, {ByteLength}B) "
             + $"logical={LogicalMinimum}..{LogicalMaximum} flags=0x{Flags:X3} [{kind}]";
    }
}

/// <summary>Minimal HID report descriptor parser: items, report id tracking and bit layout.</summary>
public sealed class HidReportDescriptor
{
    public byte[] Raw { get; }
    public List<HidItem> Items { get; } = new();
    public List<HidReportField> Fields { get; } = new();
    public List<(byte Id, string Kind, int ByteLength)> ReportLengths { get; } = new();

    public HidReportDescriptor(byte[] raw)
    {
        Raw = raw;
        Parse();
    }

    private sealed class GlobalState
    {
        public ushort UsagePage;
        public int LogicalMinimum;
        public int LogicalMaximum;
        public int ReportSize;
        public int ReportCount;
        public byte ReportId;
        public GlobalState Clone() => (GlobalState)MemberwiseClone();
    }

    private void Parse()
    {
        var g = new GlobalState();
        var stack = new Stack<GlobalState>();
        var localUsages = new List<uint>();
        uint usageMin = 0, usageMax = 0;
        var bitOffsets = new Dictionary<(byte Id, string Kind), int>();

        int i = 0;
        while (i < Raw.Length)
        {
            byte prefix = Raw[i];
            if (prefix == 0xFE)
            {
                // Long item: bDataSize, bLongItemTag, data...
                if (i + 2 >= Raw.Length) break;
                int size = Raw[i + 1];
                int total = 3 + size;
                Items.Add(new HidItem(prefix, -1, Raw[i + 2], 0, Raw.AsSpan(i, Math.Min(total, Raw.Length - i)).ToArray()));
                i += total;
                continue;
            }

            int bSize = prefix & 0x03;
            int bType = (prefix >> 2) & 0x03;
            int bTag = (prefix >> 4) & 0x0F;
            int dataLen = bSize == 3 ? 4 : bSize;
            if (i + 1 + dataLen > Raw.Length) break;

            var data = Raw.AsSpan(i + 1, dataLen).ToArray();
            uint value = bSize switch
            {
                0 => 0u,
                1 => data[0],
                2 => BitConverter.ToUInt16(data),
                3 => BitConverter.ToUInt32(data),
                _ => 0u
            };

            var item = new HidItem(prefix, bType, bTag, value, data);
            Items.Add(item);

            if (bType == 0) // Main
            {
                switch (bTag)
                {
                    case 0x8: // Input
                    case 0x9: // Output
                    case 0xB: // Feature
                        {
                            string kind = bTag switch { 0x8 => "Input", 0x9 => "Output", _ => "Feature" };
                            var key = (g.ReportId, kind);
                            int bitOffset = bitOffsets.TryGetValue(key, out var b) ? b : 0;
                            int bits = g.ReportSize * g.ReportCount;
                            int byteOffset = kind == "Input" ? 1 : 1; // report id prefix when id != 0
                            if (g.ReportId == 0) byteOffset = 0;
                            var usages = new List<uint>();
                            if (localUsages.Count > 0) usages.AddRange(localUsages);
                            else if (usageMax >= usageMin)
                            {
                                for (uint u = usageMin; u <= usageMax && usages.Count < 256; u++) usages.Add(u);
                            }

                            Fields.Add(new HidReportField(
                                kind, g.ReportId, g.UsagePage, usageMin, usageMax,
                                g.ReportCount, g.ReportSize, g.LogicalMinimum, g.LogicalMaximum,
                                bitOffset, byteOffset + bitOffset / 8, (bits + 7) / 8,
                                value, usages));

                            bitOffsets[key] = bitOffset + bits;
                            localUsages.Clear();
                            usageMin = usageMax = 0;
                            break;
                        }
                    case 0xC: // EndCollection
                        localUsages.Clear();
                        break;
                    default: // Collection
                        localUsages.Clear();
                        break;
                }
            }
            else if (bType == 1) // Global
            {
                switch (bTag)
                {
                    case 0x0: g.UsagePage = (ushort)value; break;
                    case 0x1: g.LogicalMinimum = (int)item.SignedValue; break;
                    case 0x2: g.LogicalMaximum = (int)item.SignedValue; break;
                    case 0x7: g.ReportSize = (int)value; break;
                    case 0x8: g.ReportId = (byte)value; break;
                    case 0x9: g.ReportCount = (int)value; break;
                    case 0xA: stack.Push(g.Clone()); break;
                    case 0xB: if (stack.Count > 0) g = stack.Pop(); break;
                }
            }
            else if (bType == 2) // Local
            {
                switch (bTag)
                {
                    case 0x0: localUsages.Add(value); break;
                    case 0x1: usageMin = value; break;
                    case 0x2: usageMax = value; break;
                }
            }

            i += 1 + dataLen;
        }
    }

    public string DumpStructure()
    {
        var sb = new System.Text.StringBuilder();
        int depth = 0;
        foreach (var item in Items)
        {
            if (item.Type == 0 && item.Tag == 0xC) depth = Math.Max(0, depth - 1);
            sb.Append(new string(' ', depth * 2)).AppendLine(item.ToString());
            if (item.Type == 0 && item.Tag == 0xA) depth++;
        }
        return sb.ToString();
    }

    public string DumpFields()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var f in Fields) sb.AppendLine(f.Describe());
        return sb.ToString();
    }

    public static string Hex(byte[] data, int bytesPerLine = 16)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < data.Length; i += bytesPerLine)
        {
            sb.Append(i.ToString("X4")).Append(": ");
            for (int j = i; j < Math.Min(i + bytesPerLine, data.Length); j++) sb.Append(data[j].ToString("X2")).Append(' ');
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
