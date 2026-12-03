using GeminiVisionApp.Models;

namespace GeminiVisionApp.Services;

/// <summary>
/// Интерфейс за услуга, осъществяваща мултимодална комуникация с Google Gemini AI.
/// </summary>
public interface IGeminiVisionService
{
    Task<ImageAnalysisResult> AnalyzeImageAsync(
        ImageAnalysisRequest request,
        CancellationToken cancellationToken = default);

    Task<List<ImageAnalysisResult>> CompareModelsAsync(
    byte[] imageBytes,
    string mimeType,
    string prompt,
    string[]? models = null,
    CancellationToken cancellationToken = default);
}
