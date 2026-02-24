using System.Buffers.Binary;
using HeifEncoder.NativeLib;

namespace HeifEncoder;

/// <summary>
/// Minimal HEIC (HEIF+HEVC) muxer implemented in pure C#.
/// CPU is used only for container/box writing; HEVC bitstream is produced by NVENC.
/// </summary>
public sealed class ManagedHeicMuxer
{
    private readonly object _cacheLock = new();
    private byte[]? _cachedHvcC;

    private byte[]? _cachedMetaTemplate;
    private int _cachedMetaTemplateWidth;
    private int _cachedMetaTemplateHeight;
    private int _cachedMetaTemplateHvccHash;
    private int _cachedMetaIlocBaseOffsetPos;
    private int _cachedMetaIlocExtentLengthPos;

    private static readonly byte[] s_ftyp = HeifBoxes.BuildFtyp();

    public Task MuxToHeicAsync(byte[] hevcAnnexB, string outputPath, int width, int height, byte[]? hvcc, CancellationToken cancellationToken)
        => MuxToHeicAsync((ReadOnlyMemory<byte>)hevcAnnexB, outputPath, width, height, hvcc, cancellationToken);

    public Task MuxToHeicAsync(ReadOnlyMemory<byte> hevcAnnexB, string outputPath, int width, int height, byte[]? hvcc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath)) ?? ".");

        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new StreamHeifWriter(fs);
        _ = MuxToHeicToWriter(hevcAnnexB, width, height, hvcc, writer);
        return Task.CompletedTask;
    }

    public byte[] MuxToHeicBytes(byte[] hevcAnnexB, int width, int height, byte[]? hvcc)
        => MuxToHeicBytes((ReadOnlyMemory<byte>)hevcAnnexB, width, height, hvcc);

    public byte[] MuxToHeicBytes(ReadOnlyMemory<byte> hevcAnnexB, int width, int height, byte[]? hvcc)
    {
        ReadOnlySpan<byte> hevcSpan = hevcAnnexB.Span;
        bool looksAnnexB = hevcSpan.Length >= 3 && hevcSpan[0] == 0 && hevcSpan[1] == 0 && (hevcSpan[2] == 1 || (hevcSpan.Length >= 4 && hevcSpan[2] == 0 && hevcSpan[3] == 1));

        byte[]? vps = null;
        byte[]? sps = null;
        byte[]? pps = null;
        int sampleSize = 0;
        if (looksAnnexB)
        {
            ExtractParamSetsAndSampleSizeFromAnnexB(hevcSpan, ref vps, ref sps, ref pps, out sampleSize);
        }

        byte[] hvcC;
        if (hvcc != null && hvcc.Length > 0 && LooksLikeHvccRecord(hvcc))
        {
            hvcC = hvcc;
        }
        else
        {
            lock (_cacheLock)
            {
                if (_cachedHvcC != null)
                {
                    hvcC = _cachedHvcC;
                }
                else
                {
                    if ((vps == null || sps == null || pps == null) && hvcc != null && hvcc.Length > 0)
                    {
                        bool extraLooksAnnexB = hvcc.Length >= 3 && hvcc[0] == 0 && hvcc[1] == 0 && (hvcc[2] == 1 || (hvcc.Length >= 4 && hvcc[2] == 0 && hvcc[3] == 1));
                        if (extraLooksAnnexB)
                        {
                            ExtractParamSetsAndSampleSizeFromAnnexB(hvcc, ref vps, ref sps, ref pps, out _);
                        }
                    }

                    if (vps == null || sps == null || pps == null)
                    {
                        throw new InvalidOperationException("HEVC bitstream missing VPS/SPS/PPS and no valid hvcC extradata provided.");
                    }

                    var spsInfo = HevcSpsParser.ParseForHvcc(sps);
                    hvcC = HvccBuilder.Build(vps, sps, pps, spsInfo);
                    _cachedHvcC = hvcC;
                }
            }
        }

        byte[]? itemData = null;
        int itemDataLength;
        if (looksAnnexB)
        {
            itemData = BuildLengthPrefixedSampleFromAnnexB(hevcSpan, sampleSize);
            itemDataLength = itemData.Length;
        }
        else
        {
            itemDataLength = hevcSpan.Length;
        }

        byte[] meta;
        int ilocBaseOffsetPos;
        int ilocExtentLengthPos;
        lock (_cacheLock)
        {
            EnsureMetaTemplate(width, height, hvcC);
            meta = (byte[])_cachedMetaTemplate!.Clone();
            ilocBaseOffsetPos = _cachedMetaIlocBaseOffsetPos;
            ilocExtentLengthPos = _cachedMetaIlocExtentLengthPos;
        }

        uint mdatPayloadOffset = (uint)(s_ftyp.Length + meta.Length + 8);
        WriteU32BE(meta, ilocBaseOffsetPos, mdatPayloadOffset);
        WriteU32BE(meta, ilocExtentLengthPos, (uint)itemDataLength);

        int outLen = checked(s_ftyp.Length + meta.Length + 8 + itemDataLength);
        var outBytes = new byte[outLen];

        int o = 0;
        Buffer.BlockCopy(s_ftyp, 0, outBytes, o, s_ftyp.Length);
        o += s_ftyp.Length;
        Buffer.BlockCopy(meta, 0, outBytes, o, meta.Length);
        o += meta.Length;

        // mdat header
        Span<byte> mdatHeader = outBytes.AsSpan(o, 8);
        uint mdatSize = checked((uint)(8 + itemDataLength));
        BinaryPrimitives.WriteUInt32BigEndian(mdatHeader[..4], mdatSize);
        mdatHeader[4] = (byte)'m';
        mdatHeader[5] = (byte)'d';
        mdatHeader[6] = (byte)'a';
        mdatHeader[7] = (byte)'t';
        o += 8;

        // mdat payload
        if (looksAnnexB)
        {
            itemData!.AsSpan().CopyTo(outBytes.AsSpan(o, itemDataLength));
        }
        else
        {
            hevcSpan.CopyTo(outBytes.AsSpan(o, itemDataLength));
        }

        return outBytes;
    }

    internal long MuxToHeicToWriter(byte[] hevcAnnexB, int width, int height, byte[]? hvcc, IHeifWriter writer)
        => MuxToHeicToWriter((ReadOnlyMemory<byte>)hevcAnnexB, width, height, hvcc, writer);

    internal long MuxToHeicToWriter(ReadOnlyMemory<byte> hevcAnnexB, int width, int height, byte[]? hvcc, IHeifWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        ReadOnlySpan<byte> hevcSpan = hevcAnnexB.Span;
        bool looksAnnexB = hevcSpan.Length >= 3 && hevcSpan[0] == 0 && hevcSpan[1] == 0 && (hevcSpan[2] == 1 || (hevcSpan.Length >= 4 && hevcSpan[2] == 0 && hevcSpan[3] == 1));
        int itemDataLength;
        byte[]? vps = null;
        byte[]? sps = null;
        byte[]? pps = null;

        byte[] hvcC;
        if (hvcc != null && hvcc.Length > 0 && LooksLikeHvccRecord(hvcc))
        {
            hvcC = hvcc;
        }
        else
        {
            lock (_cacheLock)
            {
                if (_cachedHvcC != null)
                {
                    hvcC = _cachedHvcC;
                }
                else
                {
                    if (looksAnnexB)
                    {
                        ExtractParamSetsAndSampleSizeFromAnnexB(hevcSpan, ref vps, ref sps, ref pps, out _);
                    }

                    if ((vps == null || sps == null || pps == null) && hvcc != null && hvcc.Length > 0)
                    {
                        bool extraLooksAnnexB = hvcc.Length >= 3 && hvcc[0] == 0 && hvcc[1] == 0 && (hvcc[2] == 1 || (hvcc.Length >= 4 && hvcc[2] == 0 && hvcc[3] == 1));
                        if (extraLooksAnnexB)
                        {
                            ExtractParamSetsAndSampleSizeFromAnnexB(hvcc, ref vps, ref sps, ref pps, out _);
                        }
                    }

                    if (vps == null || sps == null || pps == null)
                    {
                        throw new InvalidOperationException("HEVC bitstream missing VPS/SPS/PPS and no valid hvcC extradata provided.");
                    }

                    var spsInfo = HevcSpsParser.ParseForHvcc(sps);
                    hvcC = HvccBuilder.Build(vps, sps, pps, spsInfo);
                    _cachedHvcC = hvcC;
                }
            }
        }

        if (looksAnnexB)
        {
            ExtractParamSetsAndSampleSizeFromAnnexB(hevcSpan, ref vps, ref sps, ref pps, out itemDataLength);
        }
        else
        {
            itemDataLength = hevcSpan.Length;
        }

        byte[] meta;
        int ilocBaseOffsetPos;
        int ilocExtentLengthPos;
        lock (_cacheLock)
        {
            EnsureMetaTemplate(width, height, hvcC);
            meta = (byte[])_cachedMetaTemplate!.Clone();
            ilocBaseOffsetPos = _cachedMetaIlocBaseOffsetPos;
            ilocExtentLengthPos = _cachedMetaIlocExtentLengthPos;
        }

        uint mdatPayloadOffset = (uint)(s_ftyp.Length + meta.Length + 8);
        WriteU32BE(meta, ilocBaseOffsetPos, mdatPayloadOffset);
        WriteU32BE(meta, ilocExtentLengthPos, (uint)itemDataLength);

        // Write ftyp + meta
        writer.WriteOrThrow(s_ftyp);
        writer.WriteOrThrow(meta);

        // Write mdat header + payload without allocating mdat[]
        Span<byte> mdatHeader = stackalloc byte[8];
        uint mdatSize = checked((uint)(8 + itemDataLength));
        BinaryPrimitives.WriteUInt32BigEndian(mdatHeader[..4], mdatSize);
        mdatHeader[4] = (byte)'m';
        mdatHeader[5] = (byte)'d';
        mdatHeader[6] = (byte)'a';
        mdatHeader[7] = (byte)'t';
        writer.WriteOrThrow(mdatHeader);

        if (!looksAnnexB)
        {
            // Avoid sending a huge buffer to callback-based writers.
            const int ChunkSize = 64 * 1024;
            int offset = 0;
            while (offset < hevcSpan.Length)
            {
                int n = Math.Min(ChunkSize, hevcSpan.Length - offset);
                writer.WriteOrThrow(hevcSpan.Slice(offset, n));
                offset += n;
            }
        }
        else
        {
            WriteLengthPrefixedSampleFromAnnexB(hevcSpan, writer);
        }

        return writer.BytesWritten;
    }

    internal long MuxToHeicToWriterWithAlpha(byte[] colorHevcAnnexB, byte[] alphaHevcAnnexB, int width, int height, byte[]? colorHvcc, byte[]? alphaHvcc, IHeifWriter writer, bool premultipliedAlpha = false)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(colorHevcAnnexB);
        ArgumentNullException.ThrowIfNull(alphaHevcAnnexB);

        bool colorLooksAnnexB = colorHevcAnnexB.Length >= 3 && colorHevcAnnexB[0] == 0 && colorHevcAnnexB[1] == 0 && (colorHevcAnnexB[2] == 1 || (colorHevcAnnexB.Length >= 4 && colorHevcAnnexB[2] == 0 && colorHevcAnnexB[3] == 1));
        bool alphaLooksAnnexB = alphaHevcAnnexB.Length >= 3 && alphaHevcAnnexB[0] == 0 && alphaHevcAnnexB[1] == 0 && (alphaHevcAnnexB[2] == 1 || (alphaHevcAnnexB.Length >= 4 && alphaHevcAnnexB[2] == 0 && alphaHevcAnnexB[3] == 1));

        if (!colorLooksAnnexB || !alphaLooksAnnexB)
        {
            throw new InvalidOperationException("Alpha mux currently requires AnnexB input for both color and alpha bitstreams.");
        }

        byte[] colorHvcC = ResolveHvccFromAnnexBOrExtradata(colorHevcAnnexB, colorHvcc, useCache: true);
        byte[] alphaHvcC = ResolveHvccFromAnnexBOrExtradata(alphaHevcAnnexB, alphaHvcc, useCache: false);

        int colorSampleLen = ComputeLengthPrefixedSampleSizeFromAnnexB(colorHevcAnnexB);
        int alphaSampleLen = ComputeLengthPrefixedSampleSizeFromAnnexB(alphaHevcAnnexB);

        byte[] meta0 = HeifBoxes.BuildMetaWithAlpha(width, height, colorHvcC, alphaHvcC, baseOffset: 0, colorExtentLength: colorSampleLen, alphaExtentLength: alphaSampleLen, premultipliedAlpha: premultipliedAlpha);
        uint mdatPayloadOffset = checked((uint)(s_ftyp.Length + meta0.Length + 8));
        byte[] meta = HeifBoxes.BuildMetaWithAlpha(width, height, colorHvcC, alphaHvcC, baseOffset: mdatPayloadOffset, colorExtentLength: colorSampleLen, alphaExtentLength: alphaSampleLen, premultipliedAlpha: premultipliedAlpha);

        writer.WriteOrThrow(s_ftyp);
        writer.WriteOrThrow(meta);

        Span<byte> mdatHeader = stackalloc byte[8];
        uint mdatPayloadLength = checked((uint)(colorSampleLen + alphaSampleLen));
        uint mdatSize = checked(8 + mdatPayloadLength);
        BinaryPrimitives.WriteUInt32BigEndian(mdatHeader[..4], mdatSize);
        mdatHeader[4] = (byte)'m';
        mdatHeader[5] = (byte)'d';
        mdatHeader[6] = (byte)'a';
        mdatHeader[7] = (byte)'t';
        writer.WriteOrThrow(mdatHeader);

        WriteLengthPrefixedSampleFromAnnexB(colorHevcAnnexB, writer);
        WriteLengthPrefixedSampleFromAnnexB(alphaHevcAnnexB, writer);

        return writer.BytesWritten;
    }

    internal long MuxGridToHeicToWriter(
        IReadOnlyList<byte[]> tileHevcAnnexB,
        int tileWidth,
        int tileHeight,
        int columns,
        int rows,
        int outputWidth,
        int outputHeight,
        byte[]? hvcc,
        IHeifWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(tileHevcAnnexB);
        if (tileHevcAnnexB.Count == 0) throw new ArgumentOutOfRangeException(nameof(tileHevcAnnexB));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputHeight);

        if (tileHevcAnnexB.Count != checked(columns * rows))
        {
            throw new ArgumentException("tileHevcAnnexB.Count must equal columns*rows", nameof(tileHevcAnnexB));
        }

        // Grid item payload (uncompressed item data)
        // Signal the *actual* output size. A compliant HEIF grid decoder must crop to this size
        // even when the last row/column tile is only partially covered.
        // We keep 'clap' disabled for compatibility.
        int gridItemWidth = outputWidth;
        int gridItemHeight = outputHeight;

        byte[] gridData = HeifBoxes.BuildGridItemData((uint)gridItemWidth, (uint)gridItemHeight, rows: (ushort)rows, columns: (ushort)columns);

        // Resolve hvcC.
        // For grid tiles, assume all tiles share the same codec config.
        byte[] hvcC;
        if (hvcc != null && hvcc.Length > 0 && LooksLikeHvccRecord(hvcc))
        {
            hvcC = hvcc;
        }
        else
        {
            // Build from first tile data or encoder extradata.
            // (We do not cache across grids because tile SPS may differ with different settings.)
            var first = tileHevcAnnexB[0];
            bool looksAnnexB = first.Length >= 3 && first[0] == 0 && first[1] == 0 && (first[2] == 1 || (first.Length >= 4 && first[2] == 0 && first[3] == 1));
            if (!looksAnnexB)
            {
                throw new InvalidOperationException("Grid mux requires AnnexB input or a valid hvcC extradata record.");
            }

            byte[]? vps = null;
            byte[]? sps = null;
            byte[]? pps = null;
            ExtractParamSetsAndSampleSizeFromAnnexB(first, ref vps, ref sps, ref pps, out _);

            if ((vps == null || sps == null || pps == null) && hvcc != null && hvcc.Length > 0)
            {
                bool extraLooksAnnexB = hvcc.Length >= 3 && hvcc[0] == 0 && hvcc[1] == 0 && (hvcc[2] == 1 || (hvcc.Length >= 4 && hvcc[2] == 0 && hvcc[3] == 1));
                if (extraLooksAnnexB)
                {
                    ExtractParamSetsAndSampleSizeFromAnnexB(hvcc, ref vps, ref sps, ref pps, out _);
                }
            }

            if (vps == null || sps == null || pps == null)
            {
                throw new InvalidOperationException("HEVC bitstream missing VPS/SPS/PPS and no valid hvcC extradata provided.");
            }

            var spsInfo = HevcSpsParser.ParseForHvcc(sps);
            hvcC = HvccBuilder.Build(vps, sps, pps, spsInfo);

            // Align tile metadata with what the bitstream actually signals.
            // Some encoders pad internally, and viewers may reject HEIC if ispe(tile) disagrees with SPS.
            spsInfo.GetConformantDimensions(out int spsW, out int spsH);
            if (spsW > 0 && spsH > 0)
            {
                tileWidth = spsW;
                tileHeight = spsH;
            }
        }

        // Compute per-item payload lengths and offsets within mdat payload.
        var itemOffsets = new int[tileHevcAnnexB.Count + 1];
        var itemLengths = new int[tileHevcAnnexB.Count + 1];

        int running = 0;
        for (int i = 0; i < tileHevcAnnexB.Count; i++)
        {
            var bytes = tileHevcAnnexB[i];
            bool looksAnnexB = bytes.Length >= 3 && bytes[0] == 0 && bytes[1] == 0 && (bytes[2] == 1 || (bytes.Length >= 4 && bytes[2] == 0 && bytes[3] == 1));
            int sampleLen;
            if (looksAnnexB)
            {
                sampleLen = ComputeLengthPrefixedSampleSizeFromAnnexB(bytes);
            }
            else
            {
                sampleLen = bytes.Length;
            }

            itemOffsets[i] = running;
            itemLengths[i] = sampleLen;
            running = checked(running + sampleLen);
        }

        int gridIndex = tileHevcAnnexB.Count;
        itemOffsets[gridIndex] = running;
        itemLengths[gridIndex] = gridData.Length;
        running = checked(running + gridData.Length);
        int mdatPayloadLength = running;

        // Build meta (two-pass to resolve mdat payload offset).
        int gridItemId = tileHevcAnnexB.Count + 1;
        byte[] meta0 = HeifBoxes.BuildMetaGrid(
            tileWidth,
            tileHeight,
            gridItemWidth,
            gridItemHeight,
            tileCount: tileHevcAnnexB.Count,
            gridItemId: gridItemId,
            hvcC: hvcC,
            baseOffset: 0,
            itemOffsets: itemOffsets,
            itemLengths: itemLengths,
            cropWidth: null,
            cropHeight: null);

        uint mdatPayloadOffset = checked((uint)(s_ftyp.Length + meta0.Length + 8));
        byte[] meta = HeifBoxes.BuildMetaGrid(
            tileWidth,
            tileHeight,
            gridItemWidth,
            gridItemHeight,
            tileCount: tileHevcAnnexB.Count,
            gridItemId: gridItemId,
            hvcC: hvcC,
            baseOffset: mdatPayloadOffset,
            itemOffsets: itemOffsets,
            itemLengths: itemLengths,
            cropWidth: null,
            cropHeight: null);

        // Write ftyp + meta
        writer.WriteOrThrow(s_ftyp);
        writer.WriteOrThrow(meta);

        // Write mdat header + payload (tiles + grid data)
        Span<byte> mdatHeader = stackalloc byte[8];
        uint mdatSize = checked((uint)(8 + mdatPayloadLength));
        BinaryPrimitives.WriteUInt32BigEndian(mdatHeader[..4], mdatSize);
        mdatHeader[4] = (byte)'m';
        mdatHeader[5] = (byte)'d';
        mdatHeader[6] = (byte)'a';
        mdatHeader[7] = (byte)'t';
        writer.WriteOrThrow(mdatHeader);

        for (int i = 0; i < tileHevcAnnexB.Count; i++)
        {
            var bytes = tileHevcAnnexB[i];
            bool looksAnnexB = bytes.Length >= 3 && bytes[0] == 0 && bytes[1] == 0 && (bytes[2] == 1 || (bytes.Length >= 4 && bytes[2] == 0 && bytes[3] == 1));
            if (looksAnnexB)
            {
                WriteLengthPrefixedSampleFromAnnexB(bytes, writer);
            }
            else
            {
                // Avoid sending a huge buffer to callback-based writers.
                const int ChunkSize = 64 * 1024;
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int n = Math.Min(ChunkSize, bytes.Length - offset);
                    writer.WriteOrThrow(bytes.AsSpan(offset, n));
                    offset += n;
                }
            }
        }

        writer.WriteOrThrow(gridData);
        return writer.BytesWritten;
    }

    internal long MuxGridToHeicToWriterWithAlpha(
        IReadOnlyList<byte[]> colorTileHevcAnnexB,
        IReadOnlyList<byte[]> alphaTileHevcAnnexB,
        int tileWidth,
        int tileHeight,
        int columns,
        int rows,
        int outputWidth,
        int outputHeight,
        byte[]? hvcc,
        IHeifWriter writer,
        bool premultipliedAlpha = false)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(colorTileHevcAnnexB);
        ArgumentNullException.ThrowIfNull(alphaTileHevcAnnexB);
        if (colorTileHevcAnnexB.Count == 0) throw new ArgumentOutOfRangeException(nameof(colorTileHevcAnnexB));
        if (alphaTileHevcAnnexB.Count == 0) throw new ArgumentOutOfRangeException(nameof(alphaTileHevcAnnexB));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputHeight);

        int tileCount = checked(columns * rows);
        if (colorTileHevcAnnexB.Count != tileCount) throw new ArgumentException("colorTileHevcAnnexB.Count must equal columns*rows", nameof(colorTileHevcAnnexB));
        if (alphaTileHevcAnnexB.Count != tileCount) throw new ArgumentException("alphaTileHevcAnnexB.Count must equal columns*rows", nameof(alphaTileHevcAnnexB));

        // Two grid items: primary (color) + auxiliary alpha.
        byte[] colorGridData = HeifBoxes.BuildGridItemData((uint)outputWidth, (uint)outputHeight, rows: (ushort)rows, columns: (ushort)columns);
        byte[] alphaGridData = HeifBoxes.BuildGridItemData((uint)outputWidth, (uint)outputHeight, rows: (ushort)rows, columns: (ushort)columns);

        // Resolve shared hvcC.
        byte[] hvcC;
        if (hvcc != null && hvcc.Length > 0 && LooksLikeHvccRecord(hvcc))
        {
            hvcC = hvcc;
        }
        else
        {
            var first = colorTileHevcAnnexB[0];
            bool looksAnnexB = first.Length >= 3 && first[0] == 0 && first[1] == 0 && (first[2] == 1 || (first.Length >= 4 && first[2] == 0 && first[3] == 1));
            if (!looksAnnexB)
            {
                throw new InvalidOperationException("Grid+alpha mux requires AnnexB input or a valid hvcC extradata record.");
            }

            byte[]? vps = null;
            byte[]? sps = null;
            byte[]? pps = null;
            ExtractParamSetsAndSampleSizeFromAnnexB(first, ref vps, ref sps, ref pps, out _);

            if ((vps == null || sps == null || pps == null) && hvcc != null && hvcc.Length > 0)
            {
                bool extraLooksAnnexB = hvcc.Length >= 3 && hvcc[0] == 0 && hvcc[1] == 0 && (hvcc[2] == 1 || (hvcc.Length >= 4 && hvcc[2] == 0 && hvcc[3] == 1));
                if (extraLooksAnnexB)
                {
                    ExtractParamSetsAndSampleSizeFromAnnexB(hvcc, ref vps, ref sps, ref pps, out _);
                }
            }

            if (vps == null || sps == null || pps == null)
            {
                throw new InvalidOperationException("HEVC bitstream missing VPS/SPS/PPS and no valid hvcC extradata provided.");
            }

            var spsInfo = HevcSpsParser.ParseForHvcc(sps);
            hvcC = HvccBuilder.Build(vps, sps, pps, spsInfo);
        }

        // Compute sample sizes and mdat layout.
        // Item IDs:
        // 1..tileCount = color tiles
        // tileCount+1..2*tileCount = alpha tiles
        // 2*tileCount+1 = color grid (primary)
        // 2*tileCount+2 = alpha grid (aux)
        int itemCount = checked(2 * tileCount + 2);
        int colorGridItemId = checked(2 * tileCount + 1);
        int alphaGridItemId = checked(2 * tileCount + 2);

        var itemOffsets = new int[itemCount];
        var itemLengths = new int[itemCount];

        int mdatOffset = 0;

        for (int i = 0; i < tileCount; i++)
        {
            var bytes = colorTileHevcAnnexB[i];
            bool looksAnnexB = bytes.Length >= 3 && bytes[0] == 0 && bytes[1] == 0 && (bytes[2] == 1 || (bytes.Length >= 4 && bytes[2] == 0 && bytes[3] == 1));
            int sampleLen = looksAnnexB ? ComputeLengthPrefixedSampleSizeFromAnnexB(bytes) : bytes.Length;
            itemOffsets[i] = mdatOffset;
            itemLengths[i] = sampleLen;
            mdatOffset = checked(mdatOffset + sampleLen);
        }

        for (int i = 0; i < tileCount; i++)
        {
            var bytes = alphaTileHevcAnnexB[i];
            bool looksAnnexB = bytes.Length >= 3 && bytes[0] == 0 && bytes[1] == 0 && (bytes[2] == 1 || (bytes.Length >= 4 && bytes[2] == 0 && bytes[3] == 1));
            int sampleLen = looksAnnexB ? ComputeLengthPrefixedSampleSizeFromAnnexB(bytes) : bytes.Length;
            itemOffsets[tileCount + i] = mdatOffset;
            itemLengths[tileCount + i] = sampleLen;
            mdatOffset = checked(mdatOffset + sampleLen);
        }

        itemOffsets[colorGridItemId - 1] = mdatOffset;
        itemLengths[colorGridItemId - 1] = colorGridData.Length;
        mdatOffset = checked(mdatOffset + colorGridData.Length);

        itemOffsets[alphaGridItemId - 1] = mdatOffset;
        itemLengths[alphaGridItemId - 1] = alphaGridData.Length;
        mdatOffset = checked(mdatOffset + alphaGridData.Length);

        // Build meta in two passes for base_offset.
        byte[] meta0 = HeifBoxes.BuildMetaGridWithAlpha(
            tileWidth: tileWidth,
            tileHeight: tileHeight,
            outputWidth: outputWidth,
            outputHeight: outputHeight,
            tileCount: tileCount,
            colorGridItemId: colorGridItemId,
            alphaGridItemId: alphaGridItemId,
            hvcC: hvcC,
            baseOffset: 0,
            itemOffsets: itemOffsets,
            itemLengths: itemLengths,
            premultipliedAlpha: premultipliedAlpha);

        uint mdatPayloadOffset = checked((uint)(s_ftyp.Length + meta0.Length + 8));

        byte[] meta = HeifBoxes.BuildMetaGridWithAlpha(
            tileWidth: tileWidth,
            tileHeight: tileHeight,
            outputWidth: outputWidth,
            outputHeight: outputHeight,
            tileCount: tileCount,
            colorGridItemId: colorGridItemId,
            alphaGridItemId: alphaGridItemId,
            hvcC: hvcC,
            baseOffset: mdatPayloadOffset,
            itemOffsets: itemOffsets,
            itemLengths: itemLengths,
            premultipliedAlpha: premultipliedAlpha);

        writer.WriteOrThrow(s_ftyp);
        writer.WriteOrThrow(meta);

        Span<byte> mdatHeader = stackalloc byte[8];
        uint mdatSize = checked((uint)(8 + mdatOffset));
        BinaryPrimitives.WriteUInt32BigEndian(mdatHeader[..4], mdatSize);
        mdatHeader[4] = (byte)'m';
        mdatHeader[5] = (byte)'d';
        mdatHeader[6] = (byte)'a';
        mdatHeader[7] = (byte)'t';
        writer.WriteOrThrow(mdatHeader);

        for (int i = 0; i < tileCount; i++)
        {
            WriteLengthPrefixedSampleFromAnnexB(colorTileHevcAnnexB[i], writer);
        }
        for (int i = 0; i < tileCount; i++)
        {
            WriteLengthPrefixedSampleFromAnnexB(alphaTileHevcAnnexB[i], writer);
        }

        writer.WriteOrThrow(colorGridData);
        writer.WriteOrThrow(alphaGridData);

        return writer.BytesWritten;
    }

    private static void ExtractParamSetsAndSampleSizeFromAnnexB(byte[] annexB, ref byte[]? vps, ref byte[]? sps, ref byte[]? pps, out int sampleSize)
        => ExtractParamSetsAndSampleSizeFromAnnexB((ReadOnlySpan<byte>)annexB, ref vps, ref sps, ref pps, out sampleSize);

    private static void ExtractParamSetsAndSampleSizeFromAnnexB(ReadOnlySpan<byte> annexB, ref byte[]? vps, ref byte[]? sps, ref byte[]? pps, out int sampleSize)
    {
        sampleSize = 0;
        int i = 0;
        while (TryReadNextNal(annexB, ref i, out int nalStart, out int nalEnd, out int nalType))
        {
            int len = nalEnd - nalStart;
            if (len <= 0) continue;

            if (nalType == 32 && vps == null)
            {
                vps = annexB.Slice(nalStart, len).ToArray();
                continue;
            }

            if (nalType == 33 && sps == null)
            {
                sps = annexB.Slice(nalStart, len).ToArray();
                continue;
            }

            if (nalType == 34 && pps == null)
            {
                pps = annexB.Slice(nalStart, len).ToArray();
                continue;
            }

            if (nalType is 32 or 33 or 34) continue;
            sampleSize += 4 + len;
        }
    }

    private static void WriteLengthPrefixedSampleFromAnnexB(byte[] annexB, IHeifWriter writer)
        => WriteLengthPrefixedSampleFromAnnexB((ReadOnlySpan<byte>)annexB, writer);

    private static void WriteLengthPrefixedSampleFromAnnexB(ReadOnlySpan<byte> annexB, IHeifWriter writer)
    {
        int i = 0;
        Span<byte> lenPrefix = stackalloc byte[4];
        while (TryReadNextNal(annexB, ref i, out int nalStart, out int nalEnd, out int nalType))
        {
            int len = nalEnd - nalStart;
            if (len <= 0) continue;

            // Exclude parameter sets; they go into hvcC.
            if (nalType is 32 or 33 or 34) continue;

            BinaryPrimitives.WriteUInt32BigEndian(lenPrefix, (uint)len);
            writer.WriteOrThrow(lenPrefix);
            writer.WriteOrThrow(annexB.Slice(nalStart, len));
        }
    }

    private static int ComputeLengthPrefixedSampleSizeFromAnnexB(byte[] annexB)
        => ComputeLengthPrefixedSampleSizeFromAnnexB((ReadOnlySpan<byte>)annexB);

    private static int ComputeLengthPrefixedSampleSizeFromAnnexB(ReadOnlySpan<byte> annexB)
    {
        int total = 0;
        int i = 0;
        while (TryReadNextNal(annexB, ref i, out int nalStart, out int nalEnd, out int nalType))
        {
            int len = nalEnd - nalStart;
            if (len <= 0) continue;

            // Exclude parameter sets; they go into hvcC.
            if (nalType is 32 or 33 or 34) continue;
            total = checked(total + 4 + len);
        }
        return total;
    }

    private static byte[] BuildLengthPrefixedSampleFromAnnexB(byte[] annexB, int sampleSize)
        => BuildLengthPrefixedSampleFromAnnexB((ReadOnlySpan<byte>)annexB, sampleSize);

    private static byte[] BuildLengthPrefixedSampleFromAnnexB(ReadOnlySpan<byte> annexB, int sampleSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleSize);
        if (sampleSize == 0) return [];

        byte[] dst = new byte[sampleSize];
        Span<byte> dstSpan = dst;

        int i = 0;
        int off = 0;
        while (TryReadNextNal(annexB, ref i, out int nalStart, out int nalEnd, out int nalType))
        {
            int len = nalEnd - nalStart;
            if (len <= 0) continue;

            // Exclude parameter sets; they go into hvcC.
            if (nalType is 32 or 33 or 34) continue;

            BinaryPrimitives.WriteUInt32BigEndian(dstSpan.Slice(off, 4), (uint)len);
            off += 4;
            annexB.Slice(nalStart, len).CopyTo(dstSpan.Slice(off, len));
            off += len;
        }

        // sampleSize was precomputed; off should match. If it doesn't, we keep the defensive slice.
        return off == dst.Length ? dst : dst.AsSpan(0, off).ToArray();
    }

    private static bool TryReadNextNal(byte[] data, ref int from, out int nalStart, out int nalEnd, out int nalType)
        => TryReadNextNal((ReadOnlySpan<byte>)data, ref from, out nalStart, out nalEnd, out nalType);

    private static bool TryReadNextNal(ReadOnlySpan<byte> data, ref int from, out int nalStart, out int nalEnd, out int nalType)
    {
        while (true)
        {
            int start = FindStartCode(data, from, out int startCodeLength);
            if (start < 0)
            {
                nalStart = nalEnd = nalType = 0;
                return false;
            }

            nalStart = start + startCodeLength;
            int next = FindStartCode(data, nalStart, out _);
            nalEnd = next >= 0 ? next : data.Length;

            from = next >= 0 ? next : data.Length;

            if (nalEnd <= nalStart) continue;
            nalType = (data[nalStart] >> 1) & 0x3F;
            return true;
        }
    }

    private static int FindStartCode(byte[] data, int from, out int length)
        => FindStartCode((ReadOnlySpan<byte>)data, from, out length);

    private static int FindStartCode(ReadOnlySpan<byte> data, int from, out int length)
    {
        for (int i = from; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    length = 3;
                    return i;
                }

                if (i + 4 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    length = 4;
                    return i;
                }
            }
        }

        length = 0;
        return -1;
    }

    private static bool LooksLikeHvccRecord(byte[] hvcc)
    {
        // HVCC record per ISO/IEC 14496-15 starts with configurationVersion=1.
        // Encoder extradata may instead be AnnexB starting with 00 00 00 01.
        if (hvcc.Length < 23) return false;
        if (hvcc[0] != 1) return false;
        // lengthSizeMinusOne is stored in the low 2 bits of byte 21 in HVCC.
        int lengthSizeMinusOne = hvcc[21] & 0x3;
        return lengthSizeMinusOne is >= 0 and <= 3;
    }

    private byte[] ResolveHvccFromAnnexBOrExtradata(byte[] hevcAnnexB, byte[]? hvcc, bool useCache)
    {
        if (hvcc != null && hvcc.Length > 0 && LooksLikeHvccRecord(hvcc))
        {
            if (useCache)
            {
                lock (_cacheLock)
                {
                    _cachedHvcC ??= hvcc;
                    return _cachedHvcC;
                }
            }

            return hvcc;
        }

        byte[]? vps = null;
        byte[]? sps = null;
        byte[]? pps = null;

        if (useCache)
        {
            lock (_cacheLock)
            {
                if (_cachedHvcC != null) return _cachedHvcC;

                ExtractParamSetsAndSampleSizeFromAnnexB(hevcAnnexB, ref vps, ref sps, ref pps, out _);
                if ((vps == null || sps == null || pps == null) && hvcc != null && hvcc.Length > 0)
                {
                    bool extraLooksAnnexB = hvcc.Length >= 3 && hvcc[0] == 0 && hvcc[1] == 0 && (hvcc[2] == 1 || (hvcc.Length >= 4 && hvcc[2] == 0 && hvcc[3] == 1));
                    if (extraLooksAnnexB)
                    {
                        ExtractParamSetsAndSampleSizeFromAnnexB(hvcc, ref vps, ref sps, ref pps, out _);
                    }
                }

                if (vps == null || sps == null || pps == null) throw new InvalidOperationException("HEVC bitstream missing VPS/SPS/PPS and no valid hvcC extradata provided.");
                var spsInfo = HevcSpsParser.ParseForHvcc(sps);
                _cachedHvcC = HvccBuilder.Build(vps, sps, pps, spsInfo);
                return _cachedHvcC;
            }
        }

        ExtractParamSetsAndSampleSizeFromAnnexB(hevcAnnexB, ref vps, ref sps, ref pps, out _);
        if ((vps == null || sps == null || pps == null) && hvcc != null && hvcc.Length > 0)
        {
            bool extraLooksAnnexB = hvcc.Length >= 3 && hvcc[0] == 0 && hvcc[1] == 0 && (hvcc[2] == 1 || (hvcc.Length >= 4 && hvcc[2] == 0 && hvcc[3] == 1));
            if (extraLooksAnnexB)
            {
                ExtractParamSetsAndSampleSizeFromAnnexB(hvcc, ref vps, ref sps, ref pps, out _);
            }
        }

        if (vps == null || sps == null || pps == null) throw new InvalidOperationException("HEVC bitstream missing VPS/SPS/PPS and no valid hvcC extradata provided.");
        var info = HevcSpsParser.ParseForHvcc(sps);
        return HvccBuilder.Build(vps, sps, pps, info);
    }

    private void EnsureMetaTemplate(int width, int height, byte[] hvcC)
    {
        int hvccHash = HashHvcc(hvcC);
        if (_cachedMetaTemplate != null && _cachedMetaTemplateWidth == width && _cachedMetaTemplateHeight == height && _cachedMetaTemplateHvccHash == hvccHash)
        {
            return;
        }

        var meta = HeifBoxes.BuildMeta(width, height, hvcC, baseOffset: 0, extentLength: 0);

        int ilocTypeIdx = IndexOfFourCC(meta, "iloc");
        if (ilocTypeIdx < 4)
        {
            throw new Exception("meta 模板缺少 iloc box");
        }
        int ilocBoxStart = ilocTypeIdx - 4;

        int baseOffsetPos = ilocBoxStart + 20;
        int extentLengthPos = ilocBoxStart + 30;
        if (extentLengthPos + 4 > meta.Length)
        {
            throw new Exception("meta 模板 iloc 偏移计算失败");
        }

        _cachedMetaTemplate = meta;
        _cachedMetaTemplateWidth = width;
        _cachedMetaTemplateHeight = height;
        _cachedMetaTemplateHvccHash = hvccHash;
        _cachedMetaIlocBaseOffsetPos = baseOffsetPos;
        _cachedMetaIlocExtentLengthPos = extentLengthPos;
    }

    private static int HashHvcc(byte[] hvcC)
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + hvcC.Length;
            int take = Math.Min(hvcC.Length, 64);
            for (int i = 0; i < take; i++)
            {
                hash = (hash * 31) + hvcC[i];
            }
            return hash;
        }
    }

    private static int IndexOfFourCC(byte[] haystack, string fourcc)
    {
        if (fourcc.Length != 4) throw new ArgumentException("fourcc must be 4 chars", nameof(fourcc));
        byte b0 = (byte)fourcc[0];
        byte b1 = (byte)fourcc[1];
        byte b2 = (byte)fourcc[2];
        byte b3 = (byte)fourcc[3];
        for (int i = 0; i <= haystack.Length - 4; i++)
        {
            if (haystack[i] == b0 && haystack[i + 1] == b1 && haystack[i + 2] == b2 && haystack[i + 3] == b3)
            {
                return i;
            }
        }
        return -1;
    }

    private static void WriteU32BE(byte[] buf, int offset, uint value)
    {
        buf[offset + 0] = (byte)((value >> 24) & 0xFF);
        buf[offset + 1] = (byte)((value >> 16) & 0xFF);
        buf[offset + 2] = (byte)((value >> 8) & 0xFF);
        buf[offset + 3] = (byte)(value & 0xFF);
    }

    private struct NalUnit(int nalUnitType, byte[] data)
    {
        public int NalUnitType = nalUnitType;
        public byte[] Data = data;
    }

    private static class HevcAnnexBParser
    {
        public static List<NalUnit> SplitNalUnits(byte[] annexB)
        {
            var result = new List<NalUnit>();

            int i = 0;
            while (true)
            {
                int start = FindStartCode(annexB, i, out int startCodeLength);
                if (start < 0) break;

                int nalStart = start + startCodeLength;
                int next = FindStartCode(annexB, nalStart, out _);
                int nalEnd = next >= 0 ? next : annexB.Length;

                if (nalEnd > nalStart)
                {
                    var nal = new byte[nalEnd - nalStart];
                    Buffer.BlockCopy(annexB, nalStart, nal, 0, nal.Length);

                    int nalType = (nal[0] >> 1) & 0x3F;
                    result.Add(new NalUnit(nalType, nal));
                }

                if (next < 0) break;
                i = next;
            }

            return result;
        }

        public static byte[] ToLengthPrefixedSample(List<NalUnit> nals)
        {
            // 预计算总大小避免动态扩容
            int totalSize = 0;
            foreach (var nal in nals)
            {
                if (nal.NalUnitType is not (32 or 33 or 34))
                {
                    totalSize += 4 + nal.Data.Length;
                }
            }

            var result = new byte[totalSize];
            var span = result.AsSpan();
            int offset = 0;

            foreach (var nal in nals)
            {
                // Exclude parameter sets; they go into hvcC.
                if (nal.NalUnitType is 32 or 33 or 34) continue;

                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), (uint)nal.Data.Length);
                offset += 4;
                nal.Data.AsSpan().CopyTo(span[offset..]);
                offset += nal.Data.Length;
            }

            return result;
        }

        private static int FindStartCode(byte[] data, int from, out int length)
        {
            for (int i = from; i + 3 < data.Length; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    if (data[i + 2] == 1)
                    {
                        length = 3;
                        return i;
                    }

                    if (i + 4 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                    {
                        length = 4;
                        return i;
                    }
                }
            }

            length = 0;
            return -1;
        }
    }

    private sealed class HevcSpsHvccInfo(
        int generalProfileSpace,
        bool generalTierFlag,
        int generalProfileIdc,
        uint generalProfileCompatibilityFlags,
        ulong generalConstraintIndicatorFlags,
        int generalLevelIdc,
        int chromaFormatIdc,
        int picWidthInLumaSamples,
        int picHeightInLumaSamples,
        bool conformanceWindowFlag,
        int confWinLeftOffset,
        int confWinRightOffset,
        int confWinTopOffset,
        int confWinBottomOffset,
        int bitDepthLumaMinus8,
        int bitDepthChromaMinus8,
        int maxSubLayersMinus1)
    {
        public int GeneralProfileSpace { get; } = generalProfileSpace;
        public bool GeneralTierFlag { get; } = generalTierFlag;
        public int GeneralProfileIdc { get; } = generalProfileIdc;
        public uint GeneralProfileCompatibilityFlags { get; } = generalProfileCompatibilityFlags;
        public ulong GeneralConstraintIndicatorFlags { get; } = generalConstraintIndicatorFlags;
        public int GeneralLevelIdc { get; } = generalLevelIdc;
        public int ChromaFormatIdc { get; } = chromaFormatIdc;
        public int PicWidthInLumaSamples { get; } = picWidthInLumaSamples;
        public int PicHeightInLumaSamples { get; } = picHeightInLumaSamples;
        public bool ConformanceWindowFlag { get; } = conformanceWindowFlag;
        public int ConfWinLeftOffset { get; } = confWinLeftOffset;
        public int ConfWinRightOffset { get; } = confWinRightOffset;
        public int ConfWinTopOffset { get; } = confWinTopOffset;
        public int ConfWinBottomOffset { get; } = confWinBottomOffset;
        public int BitDepthLumaMinus8 { get; } = bitDepthLumaMinus8;
        public int BitDepthChromaMinus8 { get; } = bitDepthChromaMinus8;
        public int MaxSubLayersMinus1 { get; } = maxSubLayersMinus1;

        public void GetConformantDimensions(out int width, out int height)
        {
            int w = PicWidthInLumaSamples;
            int h = PicHeightInLumaSamples;

            if (ConformanceWindowFlag)
            {
                // HEVC conformance window crop units depend on chroma format.
                int subWidthC;
                int subHeightC;
                switch (ChromaFormatIdc)
                {
                    case 0: // monochrome
                        subWidthC = 1;
                        subHeightC = 1;
                        break;
                    case 1: // 4:2:0
                        subWidthC = 2;
                        subHeightC = 2;
                        break;
                    case 2: // 4:2:2
                        subWidthC = 2;
                        subHeightC = 1;
                        break;
                    case 3: // 4:4:4
                    default:
                        subWidthC = 1;
                        subHeightC = 1;
                        break;
                }

                w -= subWidthC * (ConfWinLeftOffset + ConfWinRightOffset);
                h -= subHeightC * (ConfWinTopOffset + ConfWinBottomOffset);
            }

            if (w <= 0 || h <= 0)
            {
                // Fallback to coded size if the bitstream is weird.
                w = PicWidthInLumaSamples;
                h = PicHeightInLumaSamples;
            }

            width = w;
            height = h;
        }
    }

    private static class HevcSpsParser
    {
        public static HevcSpsHvccInfo ParseForHvcc(byte[] spsNal)
        {
            // spsNal includes NAL header (2 bytes). Remove emulation-prevention and parse RBSP.
            if (spsNal.Length < 3) throw new InvalidOperationException("SPS too short.");

            var rbsp = Rbsp.FromNalPayload(spsNal.AsSpan(2));
            var br = new BitReader(rbsp);

            _ = br.ReadBits(4); // sps_video_parameter_set_id
            int maxSubLayersMinus1 = (int)br.ReadBits(3);
            _ = br.ReadBit(); // sps_temporal_id_nesting_flag

            // profile_tier_level(profilePresentFlag=1)
            int generalProfileSpace = (int)br.ReadBits(2);
            bool generalTierFlag = br.ReadBit();
            int generalProfileIdc = (int)br.ReadBits(5);

            uint compat = (uint)br.ReadBits(32);

            // 48 bits constraint
            ulong constraint = 0;
            constraint = (constraint << 16) | br.ReadBits(16);
            constraint = (constraint << 16) | br.ReadBits(16);
            constraint = (constraint << 16) | br.ReadBits(16);

            int levelIdc = (int)br.ReadBits(8);

            // sub_layer_profile_present_flag / sub_layer_level_present_flag
            var subProfile = new bool[8];
            var subLevel = new bool[8];
            for (int i = 0; i < maxSubLayersMinus1; i++)
            {
                subProfile[i] = br.ReadBit();
                subLevel[i] = br.ReadBit();
            }
            if (maxSubLayersMinus1 > 0)
            {
                for (int i = maxSubLayersMinus1; i < 8; i++) br.ReadBits(2); // reserved
            }
            for (int i = 0; i < maxSubLayersMinus1; i++)
            {
                if (subProfile[i])
                {
                    br.ReadBits(2 + 1 + 5); // profile_space + tier + profile_idc
                    br.ReadBits(32);
                    br.ReadBits(16);
                    br.ReadBits(16);
                    br.ReadBits(16);
                }
                if (subLevel[i]) br.ReadBits(8);
            }

            _ = br.ReadUE(); // sps_seq_parameter_set_id
            int chromaFormatIdc = (int)br.ReadUE();
            if (chromaFormatIdc == 3) _ = br.ReadBit();

            int picWidthInLumaSamples = (int)br.ReadUE();
            int picHeightInLumaSamples = (int)br.ReadUE();

            bool conformanceWindowFlag = br.ReadBit();
            int confWinLeftOffset = 0;
            int confWinRightOffset = 0;
            int confWinTopOffset = 0;
            int confWinBottomOffset = 0;
            if (conformanceWindowFlag)
            {
                confWinLeftOffset = (int)br.ReadUE();
                confWinRightOffset = (int)br.ReadUE();
                confWinTopOffset = (int)br.ReadUE();
                confWinBottomOffset = (int)br.ReadUE();
            }

            int bitDepthLumaMinus8 = (int)br.ReadUE();
            int bitDepthChromaMinus8 = (int)br.ReadUE();

            return new HevcSpsHvccInfo(
                generalProfileSpace,
                generalTierFlag,
                generalProfileIdc,
                compat,
                constraint,
                levelIdc,
                chromaFormatIdc,
                picWidthInLumaSamples,
                picHeightInLumaSamples,
                conformanceWindowFlag,
                confWinLeftOffset,
                confWinRightOffset,
                confWinTopOffset,
                confWinBottomOffset,
                bitDepthLumaMinus8,
                bitDepthChromaMinus8,
                maxSubLayersMinus1);
        }

        private static class Rbsp
        {
            public static byte[] FromNalPayload(ReadOnlySpan<byte> payload)
            {
                // remove emulation prevention 0x03 after 00 00
                var dst = new byte[payload.Length];
                int off = 0;
                int zeros = 0;
                for (int i = 0; i < payload.Length; i++)
                {
                    byte b = payload[i];
                    if (zeros >= 2 && b == 0x03)
                    {
                        zeros = 0;
                        continue;
                    }
                    dst[off++] = b;
                    zeros = b == 0 ? zeros + 1 : 0;
                }
                return off == dst.Length ? dst : dst.AsSpan(0, off).ToArray();
            }
        }

        private sealed class BitReader(byte[] data)
        {
            private readonly byte[] _data = data;
            private int _bitPos;

            public bool ReadBit() => ReadBits(1) != 0;

            public ulong ReadBits(int count)
            {
                ulong v = 0;
                for (int i = 0; i < count; i++)
                {
                    int bytePos = _bitPos >> 3;
                    int bitInByte = 7 - (_bitPos & 7);
                    _bitPos++;
                    v = (v << 1) | (ulong)(((uint)_data[bytePos] >> bitInByte) & 1u);
                }
                return v;
            }

            public ulong ReadUE()
            {
                int zeros = 0;
                while (!ReadBit()) zeros++;
                ulong suffix = zeros > 0 ? ReadBits(zeros) : 0;
                return ((1UL << zeros) - 1) + suffix;
            }
        }
    }

    private static class HvccBuilder
    {
        public static byte[] Build(byte[] vps, byte[] sps, byte[] pps, HevcSpsHvccInfo info)
        {
            // Rough estimate: base header + 3 arrays (type+count+len+nal)
            int estimated = 64 + vps.Length + sps.Length + pps.Length;
            int initialCapacity = Math.Min(1024, Math.Max(128, estimated));
            var bb = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                bb.WriteByte(1); // configurationVersion

            byte profile = (byte)((info.GeneralProfileSpace & 0x3) << 6);
            if (info.GeneralTierFlag) profile |= 0x20;
            profile |= (byte)(info.GeneralProfileIdc & 0x1F);
                bb.WriteByte(profile);

                bb.WriteUInt32(info.GeneralProfileCompatibilityFlags);

                bb.WriteByte((byte)((info.GeneralConstraintIndicatorFlags >> 40) & 0xFF));
                bb.WriteByte((byte)((info.GeneralConstraintIndicatorFlags >> 32) & 0xFF));
                bb.WriteByte((byte)((info.GeneralConstraintIndicatorFlags >> 24) & 0xFF));
                bb.WriteByte((byte)((info.GeneralConstraintIndicatorFlags >> 16) & 0xFF));
                bb.WriteByte((byte)((info.GeneralConstraintIndicatorFlags >> 8) & 0xFF));
                bb.WriteByte((byte)((info.GeneralConstraintIndicatorFlags) & 0xFF));

                bb.WriteByte((byte)(info.GeneralLevelIdc & 0xFF));

                // min_spatial_segmentation_idc: reserved(4)=1111 + 12 bits value
                ushort minSpatial = 0;
                bb.WriteByte((byte)(0xF0 | ((minSpatial >> 8) & 0x0F)));
                bb.WriteByte((byte)(minSpatial & 0xFF));

                // parallelismType: reserved(6)=111111 + 2 bits
                bb.WriteByte(0xFC);

                // chromaFormat: reserved(6)=111111 + 2 bits
                bb.WriteByte((byte)(0xFC | (info.ChromaFormatIdc & 0x3)));

                // bitDepthLumaMinus8: reserved(5)=11111 + 3 bits
                bb.WriteByte((byte)(0xF8 | (info.BitDepthLumaMinus8 & 0x7)));

                // bitDepthChromaMinus8
                bb.WriteByte((byte)(0xF8 | (info.BitDepthChromaMinus8 & 0x7)));

                // avgFrameRate
                bb.WriteByte(0);
                bb.WriteByte(0);

            // constantFrameRate(2)=0, numTemporalLayers(3)=maxSubLayers+1, temporalIdNested(1)=1, lengthSizeMinusOne(2)=3
                int numTemporalLayers = Math.Clamp(info.MaxSubLayersMinus1 + 1, 1, 7);
                byte packed = (byte)((0 << 6) | ((numTemporalLayers & 0x7) << 3) | (1 << 2) | 3);
                bb.WriteByte(packed);

                bb.WriteByte(3); // numOfArrays

                WriteArray(ref bb, 32, vps);
                WriteArray(ref bb, 33, sps);
                WriteArray(ref bb, 34, pps);

                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static void WriteArray(ref ValueByteBuilder bb, int nalType, byte[] nal)
        {
            // array_completeness(1)=1, reserved(1)=0, nal_unit_type(6)
            bb.WriteByte((byte)(0x80 | (nalType & 0x3F)));
            bb.WriteUInt16(1);
            bb.WriteUInt16((ushort)nal.Length);
            bb.Write(nal);
        }
    }

    private static class HeifBoxes
    {
        public static byte[] BuildFtyp()
        {
            var bb = new ValueByteBuilder(stackalloc byte[32]);
            try
            {
                // ftyp payload
                bb.WriteFourCC("heic");
                bb.WriteUInt32(0);
                bb.WriteFourCC("mif1");
                bb.WriteFourCC("heic");
                return WrapBox("ftyp", bb.WrittenSpan);
            }
            finally
            {
                bb.Dispose();
            }
        }

        public static byte[] BuildMdat(byte[] data)
        {
            return WrapBox("mdat", data);
        }

        public static byte[] BuildMeta(int width, int height, byte[] hvcC, uint baseOffset, int extentLength)
        {
            // meta is a FullBox
            var payload = new ValueByteBuilder(stackalloc byte[256]);
            try
            {
                payload.WriteUInt32(0); // version+flags

                // Match common HEIC ordering (and verify.heic): hdlr, pitm, iloc, iinf, iprp
                payload.Write(WrapBox("hdlr", BuildHdlrPict()));
                payload.Write(WrapBox("pitm", BuildPitmPrimary(1)));
                payload.Write(WrapBox("iloc", BuildIlocV0(baseOffset, extentLength)));
                payload.Write(WrapBox("iinf", BuildIinf()));
                payload.Write(WrapBox("iprp", BuildIprp(width, height, hvcC)));

                return WrapBox("meta", payload.WrittenSpan);
            }
            finally
            {
                payload.Dispose();
            }
        }

        public static byte[] BuildMetaWithAlpha(int width, int height, byte[] colorHvcC, byte[] alphaHvcC, uint baseOffset, int colorExtentLength, int alphaExtentLength, bool premultipliedAlpha)
        {
            var payload = new ValueByteBuilder(stackalloc byte[256]);
            try
            {
                payload.WriteUInt32(0); // version+flags

                // ordering: hdlr, pitm, iloc, iinf, iref, iprp
                payload.Write(WrapBox("hdlr", BuildHdlrPict()));
                payload.Write(WrapBox("pitm", BuildPitmPrimary(1)));
                payload.Write(WrapBox("iloc", BuildIlocV0Two(baseOffset, colorExtentLength, alphaExtentLength)));
                payload.Write(WrapBox("iinf", BuildIinfWithAlpha()));
                payload.Write(WrapBox("iref", BuildIrefAuxAlpha(primaryItemId: 1, alphaItemId: 2, premultipliedAlpha: premultipliedAlpha)));
                payload.Write(WrapBox("iprp", BuildIprpWithAlpha(width, height, colorHvcC, alphaHvcC)));

                return WrapBox("meta", payload.WrittenSpan);
            }
            finally
            {
                payload.Dispose();
            }
        }

        public static byte[] BuildMetaGrid(
            int tileWidth,
            int tileHeight,
            int outputWidth,
            int outputHeight,
            int tileCount,
            int gridItemId,
            byte[] hvcC,
            uint baseOffset,
            IReadOnlyList<int> itemOffsets,
            IReadOnlyList<int> itemLengths,
            int? cropWidth = null,
            int? cropHeight = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileCount);
            ArgumentOutOfRangeException.ThrowIfNotEqual(gridItemId, tileCount + 1);
            if (itemOffsets.Count != tileCount + 1) throw new ArgumentOutOfRangeException(nameof(itemOffsets));
            if (itemLengths.Count != tileCount + 1) throw new ArgumentOutOfRangeException(nameof(itemLengths));

            // Grid meta can be several KB even for small tile counts; start closer to reality
            // to avoid repeated growth/copies.
            int initialCapacity = Math.Min(16 * 1024, Math.Max(2048, 1024 + (tileCount * 384)));
            var payload = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                payload.WriteUInt32(0); // version+flags

                // ordering: hdlr, pitm, iloc, iinf, iref, iprp
                payload.Write(WrapBox("hdlr", BuildHdlrPict()));
                payload.Write(WrapBox("pitm", BuildPitmPrimary((ushort)gridItemId)));
                payload.Write(WrapBox("iloc", BuildIlocV0Multi(baseOffset, tileCount: tileCount, itemOffsets: itemOffsets, itemLengths: itemLengths)));
                payload.Write(WrapBox("iinf", BuildIinfGrid(tileCount: tileCount, gridItemId: gridItemId)));
                payload.Write(WrapBox("iref", BuildIrefDimg((ushort)gridItemId, tileCount: tileCount)));
                payload.Write(WrapBox("iprp", BuildIprpGrid(tileWidth, tileHeight, outputWidth, outputHeight, tileCount: tileCount, gridItemId: gridItemId, hvcC: hvcC, cropWidth: cropWidth, cropHeight: cropHeight)));

                return WrapBox("meta", payload.WrittenSpan);
            }
            finally
            {
                payload.Dispose();
            }
        }

        public static byte[] BuildMetaGridWithAlpha(
            int tileWidth,
            int tileHeight,
            int outputWidth,
            int outputHeight,
            int tileCount,
            int colorGridItemId,
            int alphaGridItemId,
            byte[] hvcC,
            uint baseOffset,
            IReadOnlyList<int> itemOffsets,
            IReadOnlyList<int> itemLengths,
            bool premultipliedAlpha)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tileCount);
            ArgumentOutOfRangeException.ThrowIfNotEqual(colorGridItemId, checked(2 * tileCount + 1));
            ArgumentOutOfRangeException.ThrowIfNotEqual(alphaGridItemId, checked(2 * tileCount + 2));

            int itemCount = checked(2 * tileCount + 2);
            if (itemOffsets.Count != itemCount) throw new ArgumentOutOfRangeException(nameof(itemOffsets));
            if (itemLengths.Count != itemCount) throw new ArgumentOutOfRangeException(nameof(itemLengths));

            int initialCapacity = Math.Min(32 * 1024, Math.Max(4096, 2048 + (tileCount * 768)));
            var payload = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                payload.WriteUInt32(0); // version+flags

                // ordering: hdlr, pitm, iloc, iinf, iref, iprp
                payload.Write(WrapBox("hdlr", BuildHdlrPict()));
                payload.Write(WrapBox("pitm", BuildPitmPrimary((ushort)colorGridItemId)));
                payload.Write(WrapBox("iloc", BuildIlocV0MultiGeneral(baseOffset, itemCount: itemCount, itemOffsets: itemOffsets, itemLengths: itemLengths)));
                payload.Write(WrapBox("iinf", BuildIinfGridWithAlpha(tileCount: tileCount, colorGridItemId: colorGridItemId, alphaGridItemId: alphaGridItemId)));
                payload.Write(WrapBox("iref", BuildIrefGridWithAlpha((ushort)colorGridItemId, (ushort)alphaGridItemId, tileCount: tileCount, premultipliedAlpha: premultipliedAlpha)));
                payload.Write(WrapBox("iprp", BuildIprpGridWithAlpha(tileWidth, tileHeight, outputWidth, outputHeight, tileCount: tileCount, colorGridItemId: colorGridItemId, alphaGridItemId: alphaGridItemId, hvcC: hvcC)));

                return WrapBox("meta", payload.WrittenSpan);
            }
            finally
            {
                payload.Dispose();
            }
        }

        private static byte[] BuildHdlrPict()
        {
            var bb = new ValueByteBuilder(stackalloc byte[64]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteUInt32(0); // pre_defined
                bb.WriteFourCC("pict");
                bb.WriteUInt32(0);
                bb.WriteUInt32(0);
                bb.WriteUInt32(0);
                bb.WriteCString("pict");
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }


        private static byte[] BuildPitmPrimary(ushort itemId)
        {
            var bb = new ValueByteBuilder(stackalloc byte[16]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteUInt16(itemId);
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIinf()
        {
            var bb = new ValueByteBuilder(stackalloc byte[128]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteUInt16(1); // entry_count (v0)
                bb.Write(WrapBox("infe", BuildInfeV2(1, "hvc1", "Primary", flags: 0)));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIinfWithAlpha()
        {
            var bb = new ValueByteBuilder(stackalloc byte[192]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteUInt16(2); // entry_count (v0)

                bb.Write(WrapBox("infe", BuildInfeV2(1, "hvc1", "Primary", flags: 0)));
                // Auxiliary alpha image (hidden).
                bb.Write(WrapBox("infe", BuildInfeV2(2, "hvc1", "Alpha", flags: 1)));

                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIinfGrid(int tileCount, int gridItemId)
        {
            int initialCapacity = Math.Min(8 * 1024, Math.Max(1024, 512 + (tileCount * 160)));
            var bb = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteUInt16((ushort)(tileCount + 1)); // entry_count (v0)

                for (int i = 1; i <= tileCount; i++)
                {
                    // Mark tiles as hidden items (libheif does this; some viewers are picky).
                    bb.Write(WrapBox("infe", BuildInfeV2((ushort)i, "hvc1", "Tile", flags: 1)));
                }

                bb.Write(WrapBox("infe", BuildInfeV2((ushort)gridItemId, "grid", "Primary", flags: 0)));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIinfGridWithAlpha(int tileCount, int colorGridItemId, int alphaGridItemId)
        {
            int initialCapacity = Math.Min(16 * 1024, Math.Max(2048, 1024 + (tileCount * 320)));
            var bb = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                bb.WriteUInt32(0); // version+flags

                int entryCount = checked(2 * tileCount + 2);
                bb.WriteUInt16((ushort)entryCount);

                // color tiles
                for (int i = 1; i <= tileCount; i++)
                {
                    bb.Write(WrapBox("infe", BuildInfeV2((ushort)i, "hvc1", "Tile", flags: 1)));
                }

                // alpha tiles
                for (int i = 1; i <= tileCount; i++)
                {
                    ushort itemId = (ushort)(tileCount + i);
                    bb.Write(WrapBox("infe", BuildInfeV2(itemId, "hvc1", "AlphaTile", flags: 1)));
                }

                bb.Write(WrapBox("infe", BuildInfeV2((ushort)colorGridItemId, "grid", "Primary", flags: 0)));
                // alpha grid is auxiliary; keep it hidden.
                bb.Write(WrapBox("infe", BuildInfeV2((ushort)alphaGridItemId, "grid", "Alpha", flags: 1)));

                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildInfeV2(ushort itemId, string itemType, string itemName, int flags)
        {
            var bb = new ValueByteBuilder(stackalloc byte[64]);
            try
            {
                // version=2, flags is 24-bit.
                bb.WriteByte(2);
                bb.WriteByte((byte)((flags >> 16) & 0xFF));
                bb.WriteByte((byte)((flags >> 8) & 0xFF));
                bb.WriteByte((byte)(flags & 0xFF));
                bb.WriteUInt16(itemId);
                bb.WriteUInt16(0); // item_protection_index
                bb.WriteFourCC(itemType);
                bb.WriteCString(itemName);
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIprp(int width, int height, byte[] hvcC)
        {
            var bb = new ValueByteBuilder(stackalloc byte[256]);
            try
            {
                // ipco: properties container
                var ipcoPayload = new ValueByteBuilder(stackalloc byte[192]);
                try
                {
                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(width, height)));
                    ipcoPayload.Write(WrapBox("hvcC", hvcC));
                    ipcoPayload.Write(WrapBox("pixi", BuildPixi()));
                    bb.Write(WrapBox("ipco", ipcoPayload.WrittenSpan));
                }
                finally
                {
                    ipcoPayload.Dispose();
                }

                // ipma: associations
                bb.Write(WrapBox("ipma", BuildIpma()));

                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIprpWithAlpha(int width, int height, byte[] colorHvcC, byte[] alphaHvcC)
        {
            var bb = new ValueByteBuilder(stackalloc byte[384]);
            try
            {
                // ipco property indexes (1-based):
                // 1=ispe(color), 2=hvcC(color), 3=pixi(color)
                // 4=ispe(alpha), 5=hvcC(alpha), 6=pixi(alpha), 7=auxC(alpha)

                var ipcoPayload = new ValueByteBuilder(stackalloc byte[320]);
                try
                {
                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(width, height)));
                    ipcoPayload.Write(WrapBox("hvcC", colorHvcC));
                    ipcoPayload.Write(WrapBox("pixi", BuildPixiRgb()));

                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(width, height)));
                    ipcoPayload.Write(WrapBox("hvcC", alphaHvcC));
                    ipcoPayload.Write(WrapBox("pixi", BuildPixiAlpha()));
                    ipcoPayload.Write(WrapBox("auxC", BuildAuxC("urn:mpeg:hevc:2015:auxid:1")));

                    bb.Write(WrapBox("ipco", ipcoPayload.WrittenSpan));
                }
                finally
                {
                    ipcoPayload.Dispose();
                }

                bb.Write(WrapBox("ipma", BuildIpmaWithAlpha()));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIprpGrid(int tileWidth, int tileHeight, int outputWidth, int outputHeight, int tileCount, int gridItemId, byte[] hvcC, int? cropWidth, int? cropHeight)
        {
            bool hasClap = cropWidth.HasValue && cropHeight.HasValue;
            var bb = new ValueByteBuilder(stackalloc byte[4096]);
            try
            {
                // ipco: properties container
                var ipcoPayload = new ValueByteBuilder(stackalloc byte[4096]);
                try
                {
                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(tileWidth, tileHeight)));
                    ipcoPayload.Write(WrapBox("hvcC", hvcC));
                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(outputWidth, outputHeight)));
                    if (hasClap)
                    {
                        ipcoPayload.Write(WrapBox("clap", BuildClap(cropWidth!.Value, cropHeight!.Value, canvasWidth: outputWidth, canvasHeight: outputHeight)));
                    }
                    ipcoPayload.Write(WrapBox("pixi", BuildPixi()));
                    bb.Write(WrapBox("ipco", ipcoPayload.WrittenSpan));
                }
                finally
                {
                    ipcoPayload.Dispose();
                }

                // ipma: associations
                bb.Write(WrapBox("ipma", BuildIpmaGrid(tileCount: tileCount, gridItemId: gridItemId, hasClap: hasClap)));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIprpGridWithAlpha(int tileWidth, int tileHeight, int outputWidth, int outputHeight, int tileCount, int colorGridItemId, int alphaGridItemId, byte[] hvcC)
        {
            var bb = new ValueByteBuilder(stackalloc byte[6144]);
            try
            {
                // ipco property indexes (1-based):
                // 1=ispe(tile)
                // 2=hvcC
                // 3=ispe(output)
                // 4=pixi(rgb)
                // 5=pixi(alpha)
                // 6=auxC(alpha)
                var ipcoPayload = new ValueByteBuilder(stackalloc byte[6144]);
                try
                {
                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(tileWidth, tileHeight)));
                    ipcoPayload.Write(WrapBox("hvcC", hvcC));
                    ipcoPayload.Write(WrapBox("ispe", BuildIspe(outputWidth, outputHeight)));
                    ipcoPayload.Write(WrapBox("pixi", BuildPixiRgb()));
                    ipcoPayload.Write(WrapBox("pixi", BuildPixiAlpha()));
                    ipcoPayload.Write(WrapBox("auxC", BuildAuxC("urn:mpeg:hevc:2015:auxid:1")));
                    bb.Write(WrapBox("ipco", ipcoPayload.WrittenSpan));
                }
                finally
                {
                    ipcoPayload.Dispose();
                }

                bb.Write(WrapBox("ipma", BuildIpmaGridWithAlpha(tileCount: tileCount, colorGridItemId: colorGridItemId, alphaGridItemId: alphaGridItemId)));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIpmaGridWithAlpha(int tileCount, int colorGridItemId, int alphaGridItemId)
        {
            int initialCapacity = Math.Min(8 * 1024, Math.Max(512, 256 + (tileCount * 48)));
            var bb = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                bb.WriteUInt32(0); // version+flags

                int entryCount = checked(2 * tileCount + 2);
                bb.WriteUInt32((uint)entryCount);

            // color tiles: ispe(tile), hvcC, pixi(rgb)
            for (ushort itemId = 1; itemId <= tileCount; itemId++)
            {
                bb.WriteUInt16(itemId);
                bb.WriteByte(3);
                bb.WriteByte((byte)(0x80 | 1));
                bb.WriteByte((byte)(0x80 | 2));
                bb.WriteByte((byte)(0x80 | 4));
            }

            // alpha tiles: ispe(tile), hvcC, pixi(alpha)
            for (ushort i = 1; i <= tileCount; i++)
            {
                ushort itemId = (ushort)(tileCount + i);
                bb.WriteUInt16(itemId);
                bb.WriteByte(3);
                bb.WriteByte((byte)(0x80 | 1));
                bb.WriteByte((byte)(0x80 | 2));
                bb.WriteByte((byte)(0x80 | 5));
            }

            // primary color grid: ispe(output), pixi(rgb)
            bb.WriteUInt16((ushort)colorGridItemId);
            bb.WriteByte(2);
            bb.WriteByte((byte)(0x80 | 3));
            bb.WriteByte((byte)(0x80 | 4));

            // alpha grid: ispe(output), pixi(alpha), auxC(alpha)
            bb.WriteUInt16((ushort)alphaGridItemId);
            bb.WriteByte(3);
            bb.WriteByte((byte)(0x80 | 3));
            bb.WriteByte((byte)(0x80 | 5));
            bb.WriteByte((byte)(0x80 | 6));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIrefGridWithAlpha(ushort colorGridItemId, ushort alphaGridItemId, int tileCount, bool premultipliedAlpha)
        {
            // iref FullBox payload: version+flags(4) + dimg(color) + dimg(alpha) + auxl (+ optional prem)
            int dimgPayloadLen = checked(4 + checked(tileCount * 2));
            int dimgBoxLen = checked(8 + dimgPayloadLen);

            const int refPayloadLen = 6;
            const int refBoxLen = 8 + refPayloadLen; // 14

            int totalLen = checked(4 + checked(dimgBoxLen + dimgBoxLen + refBoxLen + (premultipliedAlpha ? refBoxLen : 0)));

            var buf = new byte[totalLen];
            var span = buf.AsSpan();
            int o = 0;

            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags

            // dimg: color grid -> color tiles
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)dimgBoxLen);
            o += 4;
            span[o++] = (byte)'d';
            span[o++] = (byte)'i';
            span[o++] = (byte)'m';
            span[o++] = (byte)'g';
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), colorGridItemId);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)tileCount);
            o += 2;
            for (ushort toId = 1; toId <= tileCount; toId++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), toId);
                o += 2;
            }

            // dimg: alpha grid -> alpha tiles
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)dimgBoxLen);
            o += 4;
            span[o++] = (byte)'d';
            span[o++] = (byte)'i';
            span[o++] = (byte)'m';
            span[o++] = (byte)'g';
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), alphaGridItemId);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)tileCount);
            o += 2;
            ushort alphaBaseId = (ushort)(tileCount + 1);
            for (ushort i = 0; i < tileCount; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)(alphaBaseId + i));
                o += 2;
            }

            // auxl: alpha grid -> color grid
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)refBoxLen);
            o += 4;
            span[o++] = (byte)'a';
            span[o++] = (byte)'u';
            span[o++] = (byte)'x';
            span[o++] = (byte)'l';
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), alphaGridItemId);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), colorGridItemId);
            o += 2;

            if (premultipliedAlpha)
            {
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)refBoxLen);
                o += 4;
                span[o++] = (byte)'p';
                span[o++] = (byte)'r';
                span[o++] = (byte)'e';
                span[o++] = (byte)'m';
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), colorGridItemId);
                o += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
                o += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), alphaGridItemId);
                o += 2;
            }

            return buf;
        }

        private static byte[] BuildIlocV0MultiGeneral(uint baseOffset, int itemCount, IReadOnlyList<int> itemOffsets, IReadOnlyList<int> itemLengths)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(itemCount, itemOffsets.Count);
            ArgumentOutOfRangeException.ThrowIfNotEqual(itemCount, itemLengths.Count);

            const int itemEntryLen = 18;
            const int headerLen = 8;
            int totalLen = checked(headerLen + checked(itemCount * itemEntryLen));
            var buf = new byte[totalLen];
            var span = buf.AsSpan();
            int o = 0;

            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags
            span[o++] = 0x44;
            span[o++] = 0x40;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)itemCount);
            o += 2;

            for (ushort itemId = 1; itemId <= itemCount; itemId++)
            {
                int idx = itemId - 1;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), itemId);
                o += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 0);
                o += 2;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), baseOffset);
                o += 4;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
                o += 2;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)itemOffsets[idx]);
                o += 4;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)itemLengths[idx]);
                o += 4;
            }

            return buf;
        }

        private static byte[] BuildIspe(int width, int height)
        {
            // FullBox payload: 4(version+flags) + 4(width) + 4(height)
            var buf = new byte[12];
            var span = buf.AsSpan();
            span[0] = 0; span[1] = 0; span[2] = 0; span[3] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(4, 4), (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(8, 4), (uint)height);
            return buf;
        }

        private static byte[] BuildPixi() => BuildPixiRgb();

        private static byte[] BuildPixiRgb()
        {
            var buf = new byte[8];
            buf[0] = 0; buf[1] = 0; buf[2] = 0; buf[3] = 0;
            buf[4] = 3;
            buf[5] = 8;
            buf[6] = 8;
            buf[7] = 8;
            return buf;
        }

        private static byte[] BuildPixiAlpha()
        {
            var buf = new byte[6];
            buf[0] = 0; buf[1] = 0; buf[2] = 0; buf[3] = 0;
            buf[4] = 1;
            buf[5] = 8;
            return buf;
        }

        private static byte[] BuildAuxC(string auxType)
        {
            // Typically short.
            var bb = new ValueByteBuilder(stackalloc byte[128]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteCString(auxType);
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildIpma()
        {
            var buf = new byte[4 + 4 + 2 + 1 + 3];
            var span = buf.AsSpan();
            int o = 0;
            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 1);
            o += 4;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            span[o++] = 3;
            span[o++] = (byte)(0x80 | 1);
            span[o++] = (byte)(0x80 | 2);
            span[o++] = (byte)(0x80 | 3);
            return buf;
        }

        private static byte[] BuildIpmaWithAlpha()
        {
            var buf = new byte[4 + 4 + (2 + 1 + 3) + (2 + 1 + 4)];
            var span = buf.AsSpan();
            int o = 0;
            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 2);
            o += 4;

            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            span[o++] = 3;
            span[o++] = (byte)(0x80 | 1);
            span[o++] = (byte)(0x80 | 2);
            span[o++] = (byte)(0x80 | 3);

            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 2);
            o += 2;
            span[o++] = 4;
            span[o++] = (byte)(0x80 | 4);
            span[o++] = (byte)(0x80 | 5);
            span[o++] = (byte)(0x80 | 6);
            span[o++] = (byte)(0x80 | 7);
            return buf;
        }

        private static byte[] BuildIrefAuxAlpha(ushort primaryItemId, ushort alphaItemId, bool premultipliedAlpha)
        {
            // iref (FullBox) payload: version+flags(4) + auxl box (+ optional prem box)
            // auxl/prem payload: from(2) + count(2) + to(2) = 6
            const int refPayloadLen = 6;
            const int refBoxLen = 8 + refPayloadLen; // 14
            int totalLen = checked(4 + refBoxLen + (premultipliedAlpha ? refBoxLen : 0));

            var buf = new byte[totalLen];
            var span = buf.AsSpan();
            int o = 0;

            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags

            // auxl: alpha -> primary
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)refBoxLen);
            o += 4;
            span[o++] = (byte)'a';
            span[o++] = (byte)'u';
            span[o++] = (byte)'x';
            span[o++] = (byte)'l';
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), alphaItemId);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), primaryItemId);
            o += 2;

            if (premultipliedAlpha)
            {
                // prem: primary -> alpha
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)refBoxLen);
                o += 4;
                span[o++] = (byte)'p';
                span[o++] = (byte)'r';
                span[o++] = (byte)'e';
                span[o++] = (byte)'m';
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), primaryItemId);
                o += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
                o += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), alphaItemId);
                o += 2;
            }

            return buf;
        }

        private static byte[] BuildIlocV0Two(uint baseOffset, int extentLength1, int extentLength2)
        {
            const int itemEntryLen = 18;
            const int headerLen = 8;
            var buf = new byte[headerLen + 2 * itemEntryLen];
            var span = buf.AsSpan();
            int o = 0;

            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags
            span[o++] = 0x44;
            span[o++] = 0x40;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 2);
            o += 2;

            // item 1
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 0);
            o += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), baseOffset);
            o += 4;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 0);
            o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)extentLength1);
            o += 4;

            // item 2
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 2);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 0);
            o += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), baseOffset);
            o += 4;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)extentLength1);
            o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)extentLength2);
            o += 4;

            return buf;
        }

        private static byte[] BuildIpmaGrid(int tileCount, int gridItemId, bool hasClap)
        {
            int initialCapacity = Math.Min(1024, 128 + (tileCount * 16));
            var bb = new ValueByteBuilder(stackalloc byte[initialCapacity]);
            try
            {
                bb.WriteUInt32(0); // version+flags
                bb.WriteUInt32((uint)(tileCount + 1)); // entry_count

            // Properties in ipco (1-based):
            // 1 = ispe(tile)
            // 2 = hvcC
            // 3 = ispe(output)
            // 4 = clap (optional)
            // 4/5 = pixi (last)

            byte pixiIndex = (byte)(hasClap ? 5 : 4);

            for (ushort itemId = 1; itemId <= tileCount; itemId++)
            {
                bb.WriteUInt16(itemId);
                bb.WriteByte(3);
                bb.WriteByte((byte)(0x80 | 1));
                bb.WriteByte((byte)(0x80 | 2));
                bb.WriteByte((byte)(0x80 | pixiIndex));
            }

            bb.WriteUInt16((ushort)gridItemId);
            bb.WriteByte((byte)(hasClap ? 3 : 2));
            bb.WriteByte((byte)(0x80 | 3));
            if (hasClap)
            {
                // clap should not be essential (some decoders ignore it but still render).
                bb.WriteByte(4);
            }

                bb.WriteByte((byte)(0x80 | pixiIndex));
                return bb.ToArray();
            }
            finally
            {
                bb.Dispose();
            }
        }

        private static byte[] BuildClap(int cropWidth, int cropHeight, int canvasWidth, int canvasHeight)
        {
            // clean aperture box (clap) as per ISO/IEC 14496-12.
            // We crop the full canvas (canvasWidth/canvasHeight) down to cropWidth/cropHeight.
            // Anchor crop to top-left by shifting the clean aperture center.
            var buf = new byte[4 + 8 * 4];
            var span = buf.AsSpan();
            int o = 0;
            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags

            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)cropWidth); o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 1); o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)cropHeight); o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 1); o += 4;

            BinaryPrimitives.WriteInt32BigEndian(span.Slice(o, 4), cropWidth - canvasWidth); o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 2); o += 4;
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(o, 4), cropHeight - canvasHeight); o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 2); o += 4;
            return buf;
        }

        private static byte[] BuildIlocV0(uint baseOffset, int extentLength)
        {
            // Match verify.heic: iloc version 0 with base_offset_size=4.
            // FullBox payload size:
            // 4(version+flags) + 2(size fields) + 2(item_count) + 18(item entry)
            const int itemEntryLen = 18;
            const int headerLen = 8;
            var buf = new byte[headerLen + itemEntryLen];
            var span = buf.AsSpan();
            int o = 0;

            // version+flags
            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0;
            // offset_size=4, length_size=4, base_offset_size=4
            span[o++] = 0x44;
            span[o++] = 0x40;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;

            // item 1
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 0);
            o += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), baseOffset);
            o += 4;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
            o += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), 0);
            o += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)extentLength);
            o += 4;

            return buf;
        }

        private static byte[] BuildIlocV0Multi(uint baseOffset, int tileCount, IReadOnlyList<int> itemOffsets, IReadOnlyList<int> itemLengths)
        {
            int itemCount = checked(tileCount + 1);
            if (itemOffsets.Count != itemCount) throw new ArgumentOutOfRangeException(nameof(itemOffsets));
            if (itemLengths.Count != itemCount) throw new ArgumentOutOfRangeException(nameof(itemLengths));

            const int itemEntryLen = 18;
            const int headerLen = 8;
            int totalLen = checked(headerLen + checked(itemCount * itemEntryLen));
            var buf = new byte[totalLen];
            var span = buf.AsSpan();
            int o = 0;

            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags
            span[o++] = 0x44;
            span[o++] = 0x40;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)itemCount);
            o += 2;

            for (ushort itemId = 1; itemId <= itemCount; itemId++)
            {
                int idx = itemId - 1;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), itemId);
                o += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 0);
                o += 2;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), baseOffset);
                o += 4;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), 1);
                o += 2;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)itemOffsets[idx]);
                o += 4;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)itemLengths[idx]);
                o += 4;
            }

            return buf;
        }

        private static byte[] BuildIrefDimg(ushort fromItemId, int tileCount)
        {
            // iref (FullBox) payload: version+flags(4) + one ref-type box ('dimg')
            // dimg payload: from(2) + count(2) + tileCount*toId(2)
            int dimgPayloadLen = checked(4 + checked(tileCount * 2));
            int dimgBoxLen = checked(8 + dimgPayloadLen);
            int totalLen = checked(4 + dimgBoxLen);

            var buf = new byte[totalLen];
            var span = buf.AsSpan();
            int o = 0;

            span[o++] = 0; span[o++] = 0; span[o++] = 0; span[o++] = 0; // version+flags

            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)dimgBoxLen);
            o += 4;
            span[o++] = (byte)'d';
            span[o++] = (byte)'i';
            span[o++] = (byte)'m';
            span[o++] = (byte)'g';

            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), fromItemId);
            o += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)tileCount);
            o += 2;
            for (ushort toId = 1; toId <= tileCount; toId++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), toId);
                o += 2;
            }

            return buf;
        }

        public static byte[] BuildGridItemData(uint outputWidth, uint outputHeight, ushort rows, ushort columns)
        {
            if (rows == 0) throw new ArgumentOutOfRangeException(nameof(rows));
            if (columns == 0) throw new ArgumentOutOfRangeException(nameof(columns));
            if (rows > 256) throw new ArgumentOutOfRangeException(nameof(rows), "Grid rows must fit in 8-bit (<=256)");
            if (columns > 256) throw new ArgumentOutOfRangeException(nameof(columns), "Grid columns must fit in 8-bit (<=256)");

            bool use32 = outputWidth > 0xFFFF || outputHeight > 0xFFFF;
            var data = new byte[use32 ? 12 : 8];
            data[0] = 0; // version
            byte flags = 0;
            if (use32) flags |= 1;
            data[1] = flags;
            data[2] = (byte)(rows - 1);
            data[3] = (byte)(columns - 1);

            if (use32)
            {
                data[4] = (byte)((outputWidth >> 24) & 0xFF);
                data[5] = (byte)((outputWidth >> 16) & 0xFF);
                data[6] = (byte)((outputWidth >> 8) & 0xFF);
                data[7] = (byte)(outputWidth & 0xFF);
                data[8] = (byte)((outputHeight >> 24) & 0xFF);
                data[9] = (byte)((outputHeight >> 16) & 0xFF);
                data[10] = (byte)((outputHeight >> 8) & 0xFF);
                data[11] = (byte)(outputHeight & 0xFF);
            }
            else
            {
                data[4] = (byte)((outputWidth >> 8) & 0xFF);
                data[5] = (byte)(outputWidth & 0xFF);
                data[6] = (byte)((outputHeight >> 8) & 0xFF);
                data[7] = (byte)(outputHeight & 0xFF);
            }

            return data;
        }

        private static byte[] WrapBox(string type, ReadOnlySpan<byte> payload)
        {
            if (type.Length != 4) throw new ArgumentException("type must be 4 chars", nameof(type));
            int len = checked(8 + payload.Length);
            var box = new byte[len];
            var span = box.AsSpan();
            BinaryPrimitives.WriteUInt32BigEndian(span[..4], (uint)len);
            span[4] = (byte)type[0];
            span[5] = (byte)type[1];
            span[6] = (byte)type[2];
            span[7] = (byte)type[3];
            payload.CopyTo(span[8..]);
            return box;
        }

        private static byte[] WrapBox(string type, byte[] payload) => WrapBox(type, (ReadOnlySpan<byte>)payload);

        private sealed class BeWriter(Stream s) : IDisposable
        {
            private readonly Stream _s = s;

            public void WriteByte(byte b) => _s.WriteByte(b);
            public void WriteUInt16(ushort v)
            {
                Span<byte> tmp = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(tmp, v);
                _s.Write(tmp);
            }
            public void WriteUInt32(uint v)
            {
                Span<byte> tmp = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(tmp, v);
                _s.Write(tmp);
            }
            public void WriteInt32(int v)
            {
                Span<byte> tmp = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(tmp, v);
                _s.Write(tmp);
            }
            public void WriteFourCC(string fourcc)
            {
                if (fourcc.Length != 4) throw new ArgumentException("fourcc must be 4 chars", nameof(fourcc));
                Span<byte> tmp = [(byte)fourcc[0], (byte)fourcc[1], (byte)fourcc[2], (byte)fourcc[3]];
                _s.Write(tmp);
            }
            public void WriteCString(string s)
            {
                // Avoid small heap allocations for typical short box strings.
                if (s.Length <= 128)
                {
                    Span<byte> tmp = stackalloc byte[128];
                    int n = System.Text.Encoding.ASCII.GetBytes(s.AsSpan(), tmp);
                    _s.Write(tmp[..n]);
                }
                else
                {
                    byte[] bytes = System.Text.Encoding.ASCII.GetBytes(s);
                    _s.Write(bytes, 0, bytes.Length);
                }
                _s.WriteByte(0);
            }

            public void Dispose() { }
        }
    }
}
