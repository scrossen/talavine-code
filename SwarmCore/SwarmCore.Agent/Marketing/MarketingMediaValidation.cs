using System.Buffers.Binary;
using System.IO.Compression;

namespace SwarmCore.Agent.Marketing;

/// <summary>Validates bounded PNG pixels and MP4 container metadata from original bytes, not client assertions.</summary>
public static class MarketingMediaValidation
{
    public static void ValidateSourcePng(byte[] data, int width, int height)
    {
        try
        {
            if (data.Length > MarketingVisualPolicy.MaximumEncodedBytes || width is < 32 or > 8192 || height is < 32 or > 8192
                || (long)width * height > MarketingVisualPolicy.MaximumPixels) throw new InvalidDataException();
            Png(data, width, height, source: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException or ArgumentOutOfRangeException)
        { throw new ArgumentException("The observed source image is incomplete or its bounded dimensions do not match."); }
    }
    public static void ValidateArtworkPng(byte[] data, int width, int height)
    {
        try
        {
            if (data.Length > MarketingCampaignPolicy.MaximumAssetBytes || !MarketingFinishedArtworkPolicy.Dimensions(width, height)) throw new InvalidDataException();
            Png(data, width, height, source: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException or ArgumentOutOfRangeException)
        { throw new ArgumentException("The finished artwork is not a complete bounded PNG with its declared dimensions."); }
    }
    public static void Validate(byte[] data, MarketingCreativeAsset asset)
    {
        try
        {
            if (asset.MimeType == "image/png" && asset.ArtworkKind == MarketingFinishedArtworkPolicy.Kind) ValidateArtworkPng(data, asset.Width, asset.Height);
            else if (asset.ArtworkKind is not null) throw new InvalidDataException();
            else if (asset.MimeType == "image/png") Png(data, asset.Width, asset.Height);
            else if (asset.MimeType == "video/mp4") Mp4(data, asset);
            else throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OverflowException or ArgumentOutOfRangeException)
        { throw new ArgumentException("The media file is incomplete or its dimensions and duration do not match. Render it again."); }
    }

    private static void Png(byte[] data, int width, int height, bool source = false)
    {
        if (data.Length < 45 || !data.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})
            || !source && (width != 1080 || height is not (1350 or 1920))) throw new InvalidDataException();
        using var compressed = new MemoryStream();
        var offset = 8; var chunks = 0; var finished = false; var colors = 0;
        while (offset < data.Length)
        {
            if (++chunks > 2000 || data.Length - offset < 12) throw new InvalidDataException();
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4));
            if (length < 0 || length > data.Length - offset - 12) throw new InvalidDataException();
            var type = data.AsSpan(offset + 4, 4); var content = data.AsSpan(offset + 8, length);
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8)) throw new InvalidDataException();
            uint crc = 0xffffffff;
            foreach (var value in data.AsSpan(offset + 4, length + 4))
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + length + 8, 4))) throw new InvalidDataException();
            if (chunks == 1)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13 || content[8] != 8 || content[9] is not (2 or 6)
                    || content[10] != 0 || content[11] != 0 || content[12] != 0
                    || BinaryPrimitives.ReadInt32BigEndian(content[..4]) != width
                    || BinaryPrimitives.ReadInt32BigEndian(content.Slice(4, 4)) != height) throw new InvalidDataException();
                colors = content[9] == 6 ? 4 : 3;
            }
            else if (type.SequenceEqual("IHDR"u8)) throw new InvalidDataException();
            if (type.SequenceEqual("IDAT"u8)) compressed.Write(content);
            offset += length + 12;
            if (type.SequenceEqual("IEND"u8))
            {
                if (length != 0 || offset != data.Length) throw new InvalidDataException();
                finished = true; break;
            }
        }
        if (!finished || compressed.Length == 0 || colors == 0) throw new InvalidDataException();
        compressed.Position = 0;
        using var inflater = new ZLibStream(compressed, CompressionMode.Decompress);
        var row = new byte[checked(width * colors)];
        for (int y = 0; y < height; y++)
        {
            if (inflater.ReadByte() is < 0 or > 4) throw new InvalidDataException();
            inflater.ReadExactly(row);
        }
        if (inflater.ReadByte() != -1) throw new InvalidDataException();
    }

    private readonly record struct Box(string Kind, ReadOnlyMemory<byte> Payload);
    private static List<Box> Boxes(ReadOnlyMemory<byte> bytes)
    {
        var result = new List<Box>(); var offset = 0;
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 8 || result.Count >= 2000) throw new InvalidDataException();
            var size = BinaryPrimitives.ReadUInt32BigEndian(bytes.Span.Slice(offset, 4));
            // The installed encoder emits ordinary, bounded boxes; reject ambiguous extended/to-end boxes.
            if (size < 8 || size > bytes.Length - offset) throw new InvalidDataException();
            var kind = System.Text.Encoding.ASCII.GetString(bytes.Span.Slice(offset + 4, 4));
            result.Add(new(kind, bytes.Slice(offset + 8, (int)size - 8))); offset += (int)size;
        }
        return result;
    }
    private static ReadOnlyMemory<byte> One(IEnumerable<Box> boxes, string kind)
    {
        var values = boxes.Where(x => x.Kind == kind).ToArray();
        if (values.Length != 1) throw new InvalidDataException();
        return values[0].Payload;
    }
    private static void Mp4(byte[] data, MarketingCreativeAsset asset)
    {
        var root = Boxes(data);
        if (One(root, "ftyp").Length < 8 || !root.Any(x => x.Kind == "mdat" && x.Payload.Length > 32)) throw new InvalidDataException();
        var movie = Boxes(One(root, "moov"));
        var found = false;
        foreach (var track in movie.Where(x => x.Kind == "trak"))
        {
            var media = Boxes(One(Boxes(track.Payload), "mdia"));
            var handler = One(media, "hdlr");
            if (handler.Length < 12) throw new InvalidDataException();
            if (!handler.Span.Slice(8, 4).SequenceEqual("vide"u8)) continue;
            if (found) throw new InvalidDataException();
            found = true;
            var durationHeader = One(media, "mdhd");
            var bytes = durationHeader.Span;
            if (bytes.Length < 24 || bytes[0] > 1 || bytes[0] == 1 && bytes.Length < 36) throw new InvalidDataException();
            var timescale = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(bytes[0] == 0 ? 12 : 20, 4));
            var duration = bytes[0] == 0 ? BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4))
                : BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(24, 8));
            if (timescale == 0 || asset.DurationSeconds is not { } expected || Math.Abs(duration / (double)timescale - expected) > .15)
                throw new InvalidDataException();
            var table = Boxes(One(Boxes(One(media, "minf")), "stbl"));
            var description = One(table, "stsd");
            if (description.Length < 8 || BinaryPrimitives.ReadUInt32BigEndian(description.Span.Slice(4, 4)) != 1) throw new InvalidDataException();
            var video = One(Boxes(description[8..]), "avc1");
            if (video.Length < 78 || BinaryPrimitives.ReadUInt16BigEndian(video.Span.Slice(24, 2)) != asset.Width
                || BinaryPrimitives.ReadUInt16BigEndian(video.Span.Slice(26, 2)) != asset.Height
                || One(Boxes(video[78..]), "avcC").Length < 7) throw new InvalidDataException();
        }
        if (!found) throw new InvalidDataException();
    }
}
