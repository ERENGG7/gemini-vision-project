using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GeminiVisionApp.Models;
using Microsoft.Extensions.Options;

namespace GeminiVisionApp.Services;

/// <summary>
/// Имплементация на услугата за мултимодален анализ на изображения чрез Google Gemini REST API.
/// </summary>
public class GeminiVisionService : IGeminiVisionService
{
    private readonly HttpClient _httpClient;
    private readonly GeminiOptions _options;
    private readonly ILogger<GeminiVisionService> _logger;

    private static readonly HashSet<string> SupportedMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/jpg",
        "image/webp",
        "image/gif"
    };

    public GeminiVisionService(
        HttpClient httpClient,
        IOptions<GeminiOptions> options,
        ILogger<GeminiVisionService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ImageAnalysisResult> AnalyzeImageAsync(
        ImageAnalysisRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        var stopwatch = Stopwatch.StartNew();

        // Валидация на изображението
        if (request.ImageBytes == null || request.ImageBytes.Length == 0)
        {
            return new ImageAnalysisResult
            {
                Success = false,
                ErrorMessage = "Липсват данни за изображението (празен файл)."
            };
        }

        // Валидация на MIME типа
        var mimeType = string.IsNullOrWhiteSpace(request.MimeType) ? "image/png" : request.MimeType.Trim();
        if (!SupportedMimeTypes.Contains(mimeType))
        {
            return new ImageAnalysisResult
            {
                Success = false,
                ErrorMessage = $"Неподдържан формат на изображението: {mimeType}. Поддържани са PNG, JPEG, WEBP и GIF."
            };
        }

        if (mimeType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase))
        {
            mimeType = "image/jpeg";
        }

        // Валидация на API ключа
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            return new ImageAnalysisResult
            {
                Success = false,
                ErrorMessage = "Не е конфигуриран Gemini API ключ."
            };
        }

        var model = string.IsNullOrWhiteSpace(request.ModelName)
            ? _options.DefaultModel
            : request.ModelName.Trim();

        var prompt = string.IsNullOrWhiteSpace(request.Prompt)
            ? "Опиши подробно какво се вижда на това изображение на български език.Разпознай всички обекти на изображението." +
            " Върни JSON масив, в който всеки елемент има полета: "
            +"\"name\" (име на обекта на български), \"confidence\" (число от 0 до 1) и \"description\" (кратко описание)."
            : request.Prompt.Trim();

        var base64Image = Convert.ToBase64String(request.ImageBytes);
        // Списък с части: промпт + първо изображение + допълнителните изображения
        var parts = new List<object>
        {
            new { text = prompt },
            new { inline_data = new { mime_type = mimeType, data = base64Image } }
        };

        foreach (var extra in request.AdditionalImages)
        {
            var extraMime = string.IsNullOrWhiteSpace(extra.MimeType) ? "image/png" : extra.MimeType.Trim();
            if (extraMime.Equals("image/jpg", StringComparison.OrdinalIgnoreCase))
            {
                extraMime = "image/jpeg";
            }

            if (extra.Bytes == null || extra.Bytes.Length == 0 || !SupportedMimeTypes.Contains(extraMime))
            {
                return new ImageAnalysisResult
                {
                    Success = false,
                    ErrorMessage = "Второто изображение е празно или във формат, който не се поддържа."
                };
            }

            parts.Add(new { inline_data = new { mime_type = extraMime, data = Convert.ToBase64String(extra.Bytes) } });
        }
        // Формиране на JSON payload за generateContent
        var payload = new
        {
            contents = new[]
            {
                new
                {
                    parts = new object[]
                    {
                        new { text = prompt },
                        new
                        {
                            inline_data = new
                            {
                                mime_type = mimeType,
                                data = base64Image
                            }
                        }
                    }
                }
            },
            generationConfig = request.AdditionalImages.Count > 0
                ? new Dictionary<string, object>()
                : new Dictionary<string, object> { ["responseMimeType"] = "application/json" }
        };

        var jsonPayload = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        var baseUrl = _options.BaseUrl.TrimEnd('/');
        var endpointUrl = $"{baseUrl}/{model}:generateContent?key={Uri.EscapeDataString(_options.ApiKey)}";

        try
        {
            using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(endpointUrl, content, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            stopwatch.Stop();

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Gemini API върна грешка {StatusCode}: {Body}", response.StatusCode, responseBody);
                return new ImageAnalysisResult
                {
                    Success = false,
                    ModelUsed = model,
                    PromptUsed = prompt,
                    MimeType = mimeType,
                    ImageSizeBytes = request.ImageBytes.Length,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
                    ErrorMessage = $"Грешка от Gemini API ({(int)response.StatusCode}): {ExtractApiError(responseBody)}"
                };
            }

            var extractedText = ExtractTextFromResponse(responseBody);
            if (string.IsNullOrWhiteSpace(extractedText))
            {
                return new ImageAnalysisResult
                {
                    Success = false,
                    ModelUsed = model,
                    PromptUsed = prompt,
                    MimeType = mimeType,
                    ImageSizeBytes = request.ImageBytes.Length,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
                    ErrorMessage = "Моделът не върна текстово описание в отговора."
                };
            }

            return new ImageAnalysisResult
            {
                Success = true,
                Description = extractedText,
                ModelUsed = model,
                PromptUsed = prompt,
                MimeType = mimeType,
                ImageSizeBytes = request.ImageBytes.Length,
                ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Изключение при комуникация с Gemini API.");
            return new ImageAnalysisResult
            {
                Success = false,
                ModelUsed = model,
                PromptUsed = prompt,
                MimeType = mimeType,
                ImageSizeBytes = request.ImageBytes.Length,
                ElapsedMilliseconds = stopwatch.ElapsedMilliseconds,
                ErrorMessage = $"Грешка при свързване с Gemini API: {ex.Message}"
            };
        }
    }
    public async Task<List<ImageAnalysisResult>> CompareModelsAsync(
        byte[] imageBytes,
        string mimeType,
        string prompt,
        string[]? models = null,
        CancellationToken cancellationToken = default)
    {
        models ??= new[] { "gemini-2.5-flash", "gemini-2.5-pro" };
        var results = new List<ImageAnalysisResult>();

        foreach (var model in models)
        {
            var result = await AnalyzeImageAsync(new ImageAnalysisRequest
            {
                ImageBytes = imageBytes,
                MimeType = mimeType,
                Prompt = prompt,
                ModelName = model
            }, cancellationToken);

            results.Add(result);

            _logger.LogInformation(
                "Модел {Model}: {Ms} ms, {Length} символа, успех: {Success}",
                model,
                result.ElapsedMilliseconds,
                result.Description?.Length ?? 0,
                result.Success);
        }

        return results;
    }
    public static string ExtractTextFromResponse(string jsonResponse)
    {
        if (string.IsNullOrWhiteSpace(jsonResponse))
            return string.Empty;

        using var doc = JsonDocument.Parse(jsonResponse);
        var root = doc.RootElement;

        if (root.TryGetProperty("candidates", out var candidates) &&
            candidates.ValueKind == JsonValueKind.Array &&
            candidates.GetArrayLength() > 0)
        {
            var firstCandidate = candidates[0];
            if (firstCandidate.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textProp) &&
                        textProp.ValueKind == JsonValueKind.String)
                    {
                        sb.AppendLine(textProp.GetString());
                    }
                }
                return sb.ToString().Trim();
            }
        }

        return string.Empty;
    }

    private static string ExtractApiError(string jsonResponse)
    {
        if (string.IsNullOrWhiteSpace(jsonResponse))
            return "Празен отговор от сървъра.";

        try
        {
            using var doc = JsonDocument.Parse(jsonResponse);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                return msg.GetString() ?? jsonResponse;
            }
        }
        catch
        {
            // Игнориране на грешка при парсване на грешката
        }

        return jsonResponse;
    }
}


