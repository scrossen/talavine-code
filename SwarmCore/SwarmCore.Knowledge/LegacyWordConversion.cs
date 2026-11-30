using System.Text;
using b2xtranslator.DocFileFormat;
using b2xtranslator.OpenXmlLib;
using b2xtranslator.StructuredStorage.Reader;
using b2xtranslator.WordprocessingMLMapping;
using ConvertedDocument = b2xtranslator.OpenXmlLib.WordprocessingML.WordprocessingDocument;

namespace SwarmCore.Knowledge;

/// <summary>Converts a binary Word original to an intermediate package for the same
/// story-aware reader used for modern Word. The package is never the original or
/// proof of visual fidelity, accepted revisions, signatures, or execution.</summary>
public static class LegacyWordConversion
{
    public static byte[] Convert(byte[] original, string scratchRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> signature = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];
        if (!original.AsSpan().StartsWith(signature))
            throw new InvalidDataException("The file is not a binary Word document; its actual format needs conversion.");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var directory = Path.Combine(scratchRoot, "legacy-word-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            using var input = new MemoryStream(original, writable: false);
            using var storage = new StructuredStorageReader(input);
            var document = new WordDocument(storage);
            DecodeCompressedPieces(document, ct);
            NormalizeRevisionFlags(document, ct);
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, "converted.docx");
            // No macros are copied or executed. Hyperlinks remain inert metadata.
            Converter.Convert(document, ConvertedDocument.Create(path, OpenXmlPackage.DocumentType.Document));
            ct.ThrowIfCancellationRequested();
            return File.ReadAllBytes(path);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void DecodeCompressedPieces(WordDocument document, CancellationToken ct)
    {
        foreach (var piece in document.PieceTable.Pieces)
        {
            ct.ThrowIfCancellationRequested();
            if (piece.encoding.CodePage == Encoding.Latin1.CodePage)
                piece.encoding = CompressedWordEncoding.Instance;
        }
        document.Text = document.PieceTable.GetAllChars(document.WordDocumentStream);
        if (document.Glossary is { } glossary) DecodeCompressedPieces(glossary, ct);
    }

    private static void NormalizeRevisionFlags(WordDocument document, CancellationToken ct)
    {
        // MS-DOC 2.6.1: 0x0801 means inserted text independently of earlier
        // formatting properties. b2x 1.0.2 mistakes those preceding properties
        // for a formatting-only revision. Give its revision detector the active
        // insertion flag first; leave all other property ordering intact.
        // https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-doc/7022285b-9621-42e9-ad4d-4e02c115ef18
        foreach (var properties in document.AllChpxFkps.SelectMany(page => page.grpchpx))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var code in new[] { 0x0800, 0x0801 })
            {
                var flags = properties.grpprl.Where(p => (int)p.OpCode == code).ToArray();
                if (flags.Length == 0) continue;
                if (flags.Any(p => p.Arguments.Length != 1 || p.Arguments[0] > 1))
                    throw new InvalidDataException("Binary Word revision flags inherit a style; an explicit revision-aware conversion is required.");
                var effective = flags[^1];
                properties.grpprl.RemoveAll(p => (int)p.OpCode == code);
                // False must not become a revision merely because the flag exists.
                if (effective.Arguments[0] == 1) properties.grpprl.Insert(0, effective);
            }
        }
        if (document.Glossary is { } glossary) NormalizeRevisionFlags(glossary, ct);
    }
}

/// <summary>MS-DOC 2.9.73's exact compressed-character mapping. It differs from
/// both ISO-8859-1 and Windows-1252; UTF-16 pieces must never pass through it.</summary>
internal sealed class CompressedWordEncoding : Encoding
{
    internal static readonly CompressedWordEncoding Instance = new();
    // https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-doc/aa2e55a2-f4f2-4795-bab5-6d9d7a0ed249
    private static char Decode(byte value) => value switch
    {
        0x82 => '\u201a', 0x83 => '\u0192', 0x84 => '\u201e', 0x85 => '\u2026',
        0x86 => '\u2020', 0x87 => '\u2021', 0x88 => '\u02c6', 0x89 => '\u2030',
        0x8a => '\u0160', 0x8b => '\u2039', 0x8c => '\u0152', 0x91 => '\u2018',
        0x92 => '\u2019', 0x93 => '\u201c', 0x94 => '\u201d', 0x95 => '\u2022',
        0x96 => '\u2013', 0x97 => '\u2014', 0x98 => '\u02dc', 0x99 => '\u2122',
        0x9a => '\u0161', 0x9b => '\u203a', 0x9c => '\u0153', 0x9f => '\u0178',
        _ => (char)value
    };
    public override int GetCharCount(byte[] bytes, int index, int count)
    {
        _ = bytes.AsSpan(index, count);
        return count;
    }
    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
    {
        var input = bytes.AsSpan(byteIndex, byteCount);
        var output = chars.AsSpan(charIndex, byteCount);
        for (var i = 0; i < input.Length; i++) output[i] = Decode(input[i]);
        return byteCount;
    }
    public override int GetMaxCharCount(int byteCount) => byteCount >= 0 ? byteCount : throw new ArgumentOutOfRangeException(nameof(byteCount));
    public override int GetByteCount(char[] chars, int index, int count) => throw new NotSupportedException("Evidence decoder is read-only.");
    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => throw new NotSupportedException("Evidence decoder is read-only.");
    public override int GetMaxByteCount(int charCount) => throw new NotSupportedException("Evidence decoder is read-only.");
}
