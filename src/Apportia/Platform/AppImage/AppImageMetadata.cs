namespace Apportia.Platform.AppImage;

public sealed record AppImageMetadata(
    string Name,
    string GenericName,
    string Comment,
    string Website,
    IReadOnlyList<string> Categories,
    string? IconTempPath);