// =====================================================================================
// IngestionController — REST API for triggering document ingestion on-demand
// =====================================================================================
//
// WHAT IS THIS?
// Provides API endpoints to trigger the Document Intelligence ingestion pipeline:
//   POST /api/ingestion/process     — Process a specific PDF document
//   POST /api/ingestion/process-all — Process all PDFs in the blob container
//
// WHY AN API ENDPOINT (vs. just running Setup)?
// The Setup project creates infrastructure (indexes, skillsets, indexers). This API
// endpoint triggers the PRODUCTION pipeline that uses Document Intelligence for:
//   - Structure-aware text extraction (markdown with headers, tables)
//   - Chart/figure extraction as images stored in blob storage
//   - Structure-aware chunking (respects sections, keeps tables whole)
//   - Batch embedding and indexing
//
// SECURITY: In production, protect these endpoints with authentication/authorization.
// This is admin functionality — only operators should trigger ingestion.
//
// INTERVIEW TIP: "We have both a managed skillset pipeline for automatic indexing
// and an on-demand API for production-grade Document Intelligence processing.
// The API extracts charts and figures that the skillset can't handle."
// =====================================================================================
using AgenticRAG.Core.Ingestion;
using Microsoft.AspNetCore.Mvc;

namespace AgenticRAG.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class IngestionController : ControllerBase
{
    private readonly DocumentIngestionService _ingestionService;
    private readonly ILogger<IngestionController> _logger;

    public IngestionController(
        DocumentIngestionService ingestionService,
        ILogger<IngestionController> logger)
    {
        _ingestionService = ingestionService;
        _logger = logger;
    }

    /// <summary>
    /// Process a specific PDF document through the Document Intelligence pipeline.
    /// Extracts text, tables, and figures; chunks; embeds; and indexes.
    /// </summary>
    [HttpPost("process")]
    public async Task<ActionResult<IngestionResult>> ProcessDocument(
        [FromBody] IngestionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.DocumentName))
            return BadRequest("DocumentName is required.");

        _logger.LogInformation("Ingestion requested for {Document}", request.DocumentName);

        var result = await _ingestionService.ProcessDocumentAsync(request.DocumentName, ct);

        if (result.Success)
            return Ok(result);
        else
            return StatusCode(500, result);
    }

    /// <summary>
    /// Process all PDF documents in the blob container.
    /// Useful for initial bulk ingestion or full reprocessing.
    /// </summary>
    [HttpPost("process-all")]
    public async Task<ActionResult<BatchIngestionResult>> ProcessAllDocuments(
        [FromBody] IngestionRequest? request, CancellationToken ct)
    {
        var reprocess = request?.ReprocessExisting ?? false;
        _logger.LogInformation("Batch ingestion requested (reprocess={Reprocess})", reprocess);

        var result = await _ingestionService.ProcessAllDocumentsAsync(reprocess, ct);
        return Ok(result);
    }
}
