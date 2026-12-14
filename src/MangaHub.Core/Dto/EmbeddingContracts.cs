namespace MangaHub.Core.Dto;

public sealed record EmbeddingExport(string Model, int Dimensions, int Pending, List<EmbeddingExportItem> Items);
public sealed record EmbeddingExportItem(Guid Id, string Title, string Fingerprint, string Text);
public sealed record EmbeddingImport(string Model, int Dimensions, List<EmbeddingImportItem> Items);
public sealed record EmbeddingImportItem(Guid Id, string Fingerprint, float[] Vector);
public sealed record EmbeddingImportResult(int Imported, int StaleOrMissing, int Invalid);
public sealed record EmbeddingCoverage(int Ready, int Pending, int NoSynopsis);
