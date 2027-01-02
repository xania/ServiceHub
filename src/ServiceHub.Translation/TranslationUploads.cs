using System.Collections.Immutable;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.Translation;

internal static class TranslationUploads
{
    public const int MaxFiles = 4;
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxRequestBytes = MaxFiles * MaxFileBytes + 32 * 1024;

    public static async Task<ImmutableArray<TranslationFile>> Read(IFormFileCollection files, CancellationToken cancellationToken)
    {
        if (files.Count is < 1 or > MaxFiles)
            return default;

        var uploads = ImmutableArray.CreateBuilder<TranslationFile>(files.Count);
        foreach (var file in files)
        {
            var name = file.FileName;
            if (file.Name != "files" || file.Length is < 1 or > MaxFileBytes ||
                name.Length is < 5 or > 100 || !char.IsAsciiLetterOrDigit(name[0]) ||
                name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_' or ' ')))
                return default;

            var extension = Path.GetExtension(name).ToLowerInvariant();
            if (extension is not (".pdf" or ".txt"))
                return default;
            using var buffer = new MemoryStream((int)file.Length);
            await file.CopyToAsync(buffer, cancellationToken);
            var bytes = buffer.ToArray();
            if (extension == ".pdf" ? !bytes.AsSpan().StartsWith("%PDF-"u8) : !IsText(bytes))
                return default;
            uploads.Add(new(Guid.NewGuid(), name, bytes));
        }
        return uploads.MoveToImmutable();
    }

    private static bool IsText(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            return text.All(character => !char.IsControl(character) || character is '\r' or '\n' or '\t');
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
