// =====================================================================================
// IngestionModels.cs — Data contracts for the Document Intelligence ingestion pipeline
// =====================================================================================
//
// WHAT IS THIS?
// These models define the data flowing through the ingestion pipeline:
//   PDF → Document Intelligence (Layout) → Figure Extraction → Chunking → Embedding → Indexing
//
// KEY MODELS:
//   IngestionResult   — Summary returned after processing a document
//   DocumentChunk     — A single chunk ready for embedding and indexing
//   ExtractedFigure   — A figure/chart extracted from a PDF and stored in blob
//   IngestionRequest  — API request to trigger ingestion
//
// INTERVIEW TIP: "We have a standalone ingestion pipeline powered by Azure Document
// Intelligence Layout model. It extracts structured text, tables as markdown, and
// figures/charts as images — then chunks, embeds, and indexes everything."
// =====================================================================================
namespace AgenticRAG.Core.Ingestion;

/// <summary>
/// Result summary returned after processing a single document through the pipeline.
/// </summary>
public class IngestionResult
{
    public string DocumentName { get; set; } = "";
    public int TotalPages { get; set; }
    public int TextChunks { get; set; }
    public int TablesExtracted { get; set; }
    public int FiguresExtracted { get; set; }
    public int ImagesStored { get; set; }
    public int ChunksIndexed { get; set; }
    public long DurationMs { get; set; }
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public bool Success => Errors.Count == 0;
}

/// <summary>
/// A single chunk of document content ready for embedding and indexing.
/// Can be text, a table (as markdown), or a figure description.
/// </summary>
public class DocumentChunk
{
    public string ChunkId { get; set; } = "";
    public string Content { get; set; } = "";
    public string ContentType { get; set; } = "text";  // "text", "table", "figure_description"
    public string Title { get; set; } = "";
    public string SectionHeading { get; set; } = "";
    public int PageNumber { get; set; }
    public string DocumentId { get; set; } = "";
    public List<string> FigureUrls { get; set; } = new();
    public ReadOnlyMemory<float>? ContentVector { get; set; }

    // RBAC: minimum role level required to see this chunk.
    // 1 = visible to all employees, 2 = visible to managers only.
    // Ingestion sets this per-document; search filters by "min_role_level le {userRole}".
    public int MinRoleLevel { get; set; } = 1;
}

/// <summary>
/// A figure/chart extracted from a PDF page and stored in blob storage.
/// </summary>
public class ExtractedFigure
{
    public string FigureId { get; set; } = "";
    public string Caption { get; set; } = "";
    public int PageNumber { get; set; }
    public string BlobPath { get; set; } = "";
    public string BlobUrl { get; set; } = "";
    public long SizeBytes { get; set; }
}

/// <summary>
/// API request to trigger document ingestion.
/// </summary>
public class IngestionRequest
{
    public string? DocumentName { get; set; }       // Specific document, or null for all PDFs
    public bool ReprocessExisting { get; set; }     // Force re-process even if already indexed

    // RBAC: role level assigned to all chunks from this document.
    // 1 = employee-visible (default), 2 = manager-only.
    public int MinRoleLevel { get; set; } = 1;
}

/// <summary>
/// Batch ingestion summary for processing multiple documents.
/// </summary>
public class BatchIngestionResult
{
    public int TotalDocuments { get; set; }
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public long TotalDurationMs { get; set; }
    public List<IngestionResult> Results { get; set; } = new();
}
