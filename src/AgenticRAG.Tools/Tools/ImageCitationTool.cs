// =====================================================================================
// ImageCitationTool — AI TOOL: Retrieves document images (charts, diagrams, tables)
// =====================================================================================
//
// SECURITY: SAS URLs are read-only, valid for 1 hour, no auth needed by the client.
// MAX 10 images returned per request to prevent huge response payloads.
// =====================================================================================
using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using AgenticRAG.Core.Configuration;

namespace AgenticRAG.Tools.Tools;

public class ImageCitationTool
{
    private readonly BlobServiceClient _blobClient;
    private readonly string _imagesContainer;

    public ImageCitationTool(BlobServiceClient blobClient, BlobStorageSettings settings)
    {
        _blobClient = blobClient;
        _imagesContainer = settings.ImageContainerName;
    }

    public async Task<string> GetDocumentImagesAsync(string documentName, int? pageNumber = null)
    {
        var container = _blobClient.GetBlobContainerClient(_imagesContainer);
        var prefix = Path.GetFileNameWithoutExtension(documentName);
        var images = new List<string>();
        int index = 1;

        await foreach (var blob in container.GetBlobsAsync(prefix: prefix))
        {
            if (pageNumber.HasValue && !blob.Name.Contains($"page{pageNumber}"))
                continue;

            var blobClient = container.GetBlobClient(blob.Name);
            var sasUri = blobClient.GenerateSasUri(BlobSasPermissions.Read,
                DateTimeOffset.UtcNow.AddHours(1));

            images.Add($"[Image {index}] {blob.Name}\n  Download: {sasUri}\n  Size: {blob.Properties.ContentLength} bytes");
            index++;

            if (index > 10) break;
        }

        return images.Count > 0
            ? $"Found {images.Count} image(s) from '{documentName}':\n\n" + string.Join("\n\n", images)
            : $"No images found for document '{documentName}'.";
    }
}
