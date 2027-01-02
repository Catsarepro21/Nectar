namespace Nectar.WinUI.Services;

public enum FileBadgeKind { Generic, Pdf, Archive, Image, Video, Document, Spreadsheet, Installer, Audio, Folder, Link }

public readonly record struct FileBadgeDescriptor(FileBadgeKind Kind, string Label, string CacheKey);

public static class FileBadgeRules
{
    public static string NormalizeExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string name = path.Trim().Replace('\\', '/').Split('/')[^1];
        int dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1) return "";
        string extension = name[dot..].ToLowerInvariant();
        // Avoid passing arbitrary paths, ADS names, or unbounded keys to shell APIs.
        return extension.Length <= 32 && extension.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? extension : "";
    }

    public static FileBadgeDescriptor Resolve(string? path, bool directory = false)
    {
        if (directory) return new(FileBadgeKind.Folder, "", "folder");
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return new(FileBadgeKind.Link, "LINK", "link");
        string ext = NormalizeExtension(path);
        var kind = ext switch
        {
            ".pdf" => FileBadgeKind.Pdf,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => FileBadgeKind.Archive,
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".heic" or ".avif" => FileBadgeKind.Image,
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" => FileBadgeKind.Video,
            ".doc" or ".docx" or ".rtf" or ".odt" => FileBadgeKind.Document,
            ".xls" or ".xlsx" or ".csv" or ".ods" => FileBadgeKind.Spreadsheet,
            ".exe" or ".msi" or ".msix" => FileBadgeKind.Installer,
            ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg" => FileBadgeKind.Audio,
            _ => FileBadgeKind.Generic
        };
        string label = ext.TrimStart('.').ToUpperInvariant();
        if (label.Length > 4) label = kind == FileBadgeKind.Image ? "IMG" : kind == FileBadgeKind.Document ? "DOC" : "FILE";
        return new(kind, label, ext.Length == 0 ? "file" : ext);
    }
}
