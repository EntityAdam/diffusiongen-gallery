using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gallery.Core.Models;
using Gallery.Core.Services.Processors;

namespace Gallery.Core.Features.Vision.Endpoints;

internal sealed partial class VisionService
{
    private readonly HttpClient httpClient;
    private readonly VisionSettings visionSettings;

    public VisionService(HttpClient httpClient, VisionSettings visionSettings)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(visionSettings);
        this.httpClient = httpClient;
        this.visionSettings = visionSettings;
    }

    private const string EndpointPolicy =
        "Use a literal loopback or private LAN IP address: 127.0.0.1, ::1, 10.x.x.x, 172.16.x.x through 172.31.x.x, or 192.168.x.x. Public addresses and hostnames are not allowed.";
    private const string SetSuggestionSystemPromptLabel = "Set suggestion system prompt";
    private const int MaximumSummaryCharacters = 160;
    private const int MaximumResponseBytes = StructuredVision.MaximumDocumentBytes * 8;
    private const int MaximumModelListResponseBytes = 1024 * 1024;
    private const int ResponseReadBufferSize = 81920;

    public static Uri Validate(VisionSettings visionSettings)
    {
        var uri = ValidateEndpoint(visionSettings.Endpoint, visionSettings.ApiKey);
        ValidateTimeout(visionSettings.RequestTimeoutSeconds);
        ValidateGenerationSettings(visionSettings);
        ValidateModel(visionSettings.Model);
        ValidateSystemPrompt(visionSettings.SystemPrompt);
        ValidateSystemPrompt(visionSettings.SetSuggestionSystemPrompt, SetSuggestionSystemPromptLabel);
        return uri;
    }

    private static void ValidateSystemPrompt(string prompt, string label = "Vision system prompt")
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new InvalidOperationException($"{label} must not be empty. Enter a prompt or restore the default.");
    }

    private static void ValidateModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException(
                $"Model '{model}' is empty; enter the name of a loaded vision-capable model.");
    }

    private static void ValidateGenerationSettings(VisionSettings visionSettings)
    {
        ValidateMaxTokens(visionSettings.StructuredAnalysisMaxTokens, "Structured vision response token limit");
        ValidateMaxTokens(visionSettings.AnalysisMaxTokens, "Vision response token limit");
        ValidateMaxTokens(visionSettings.TextMaxTokens, "Text response token limit");
        ValidateTemperature(visionSettings.AnalysisTemperature, "Vision temperature");
        ValidateTemperature(visionSettings.TextTemperature, "Text temperature");
    }

    private static void ValidateMaxTokens(int maxTokens, string label)
    {
        if (maxTokens <= 0) throw new InvalidOperationException($"{label} must be a positive whole number.");
    }

    private static void ValidateTemperature(double temperature, string label)
    {
        if (!double.IsFinite(temperature) || temperature is < 0 or > 2)
            throw new InvalidOperationException($"{label} must be between 0 and 2.");
    }

    private static void ValidateTimeout(int requestTimeoutSeconds)
    {
        if (requestTimeoutSeconds is < VisionSettings.MinRequestTimeoutSeconds or > VisionSettings.MaxRequestTimeoutSeconds)
            throw new InvalidOperationException(
                $"Request timeout {requestTimeoutSeconds} seconds must be between " +
                $"{VisionSettings.MinRequestTimeoutSeconds} and {VisionSettings.MaxRequestTimeoutSeconds} seconds.");
    }

    private static Uri ValidateEndpoint(string endpoint, string apiKey)
    {
        var hasAbsoluteUri = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri);
        var isLiteralLocalHttpEndpoint = hasAbsoluteUri
            && uri!.Scheme is "http" or "https"
            && IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ipAddress)
            && IsLocalAddress(ipAddress);
        if (!IsAllowedEndpoint(isLiteralLocalHttpEndpoint, uri))
        {
            const string endpointRejectionMessage = "The endpoint is not allowed. ";
            throw new InvalidOperationException(endpointRejectionMessage + EndpointPolicy);
        }
        if (apiKey.Any(char.IsControl))
            throw new InvalidOperationException("API key must not contain control characters.");
        return new Uri(uri!.AbsoluteUri.TrimEnd('/') + "/");
    }

    private static bool IsAllowedEndpoint(bool isLiteralLocalHttpEndpoint, Uri? uri) =>
        isLiteralLocalHttpEndpoint && uri!.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private Uri ValidateRequest(string model, int requestTimeoutSeconds)
    {
        var uri = ValidateEndpoint(visionSettings.Endpoint, visionSettings.ApiKey);
        ValidateTimeout(requestTimeoutSeconds);
        ValidateGenerationSettings(visionSettings);
        ValidateModel(model);
        return uri;
    }

    private static bool IsLocalAddress(IPAddress ipAddress)
    {
        if (IPAddress.IsLoopback(ipAddress)) return true;
        var addressBytes = ipAddress.GetAddressBytes();
        return addressBytes.Length == 4 && (addressBytes[0] == 10
            || addressBytes[0] == 172 && addressBytes[1] is >= 16 and <= 31
            || addressBytes[0] == 192 && addressBytes[1] == 168);
    }

    public async Task<IReadOnlyList<string>> GetModelsAsync(int requestTimeoutSeconds)
    {
        using var httpRequestMessage = CreateModelsRequest();
        return await SendAndReadModelsAsync(httpRequestMessage, requestTimeoutSeconds, CancellationToken.None);
    }

    private HttpRequestMessage CreateModelsRequest() =>
        new(HttpMethod.Get, new Uri(ValidateEndpoint(visionSettings.Endpoint, visionSettings.ApiKey), "models"));

    private static async Task<IReadOnlyList<string>> ReadModelsAsync(HttpResponseMessage httpResponseMessage, CancellationToken cancellationToken)
    {
        var body = await ReadBoundedResponseTextAsync(httpResponseMessage.Content, MaximumModelListResponseBytes, cancellationToken);
        using var jsonDocument = JsonDocument.Parse(body);
        if (!jsonDocument.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(
                $"The endpoint returned '{Summarize(jsonDocument.RootElement)}'; expected an OpenAI-compatible object with a data array.");
        var models = new List<string>();
        foreach (var model in data.EnumerateArray())
        {
            if (!model.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString()))
                throw new InvalidOperationException(
                    $"The endpoint returned model element '{Summarize(model)}'; each data element must be an object with a nonempty string id.");
            models.Add(id.GetString()!);
        }
        return models.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static string Summarize(JsonElement jsonElement)
    {
        var text = jsonElement.GetRawText();
        return text.Length <= MaximumSummaryCharacters ? text : text[..MaximumSummaryCharacters] + "...";
    }

    private void ApplyAuthentication(HttpRequestMessage httpRequestMessage)
    {
        if (!string.IsNullOrWhiteSpace(visionSettings.ApiKey))
            httpRequestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", visionSettings.ApiKey);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequestMessage, CancellationToken cancellationToken)
    {
        ApplyAuthentication(httpRequestMessage);
        var httpResponseMessage = await httpClient.SendAsync(httpRequestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return RequireSuccessfulResponse(httpResponseMessage);
    }

    private static HttpResponseMessage RequireSuccessfulResponse(HttpResponseMessage httpResponseMessage)
    {
        if (httpResponseMessage.IsSuccessStatusCode) return httpResponseMessage;
        var status = httpResponseMessage.StatusCode;
        httpResponseMessage.Dispose();
        var httpRequestException = new HttpRequestException(null, null, status);
        throw new InvalidOperationException($"Local LLM endpoint returned HTTP {(int)status}. Check the endpoint, API key, model and server logs.", httpRequestException);
    }

    private async Task<IReadOnlyList<string>> SendAndReadModelsAsync(HttpRequestMessage httpRequestMessage, int requestTimeoutSeconds, CancellationToken cancellationToken)
    {
        using var cancellationTokenSource = CreateRequestCancellation(requestTimeoutSeconds, cancellationToken);
        try
        {
            using var httpResponseMessage = await SendAsync(httpRequestMessage, cancellationTokenSource.Token);
            return await ReadModelsAsync(httpResponseMessage, cancellationTokenSource.Token);
        }
        catch (OperationCanceledException operationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw RequestTimedOut(requestTimeoutSeconds, operationCanceledException);
        }
    }

    private async Task<JsonDocument> SendAndReadCompletionAsync(HttpRequestMessage httpRequestMessage,
        int requestTimeoutSeconds, CancellationToken cancellationToken)
    {
        using var cancellationTokenSource = CreateRequestCancellation(requestTimeoutSeconds, cancellationToken);
        try
        {
            using var httpResponseMessage = await SendAsync(httpRequestMessage, cancellationTokenSource.Token);
            return await ReadCompletionAsync(httpResponseMessage, cancellationTokenSource.Token);
        }
        catch (OperationCanceledException operationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw RequestTimedOut(requestTimeoutSeconds, operationCanceledException);
        }
    }

    private static CancellationTokenSource CreateRequestCancellation(int requestTimeoutSeconds, CancellationToken cancellationToken)
    {
        ValidateTimeout(requestTimeoutSeconds);
        var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationTokenSource.CancelAfter(TimeSpan.FromSeconds(requestTimeoutSeconds));
        return cancellationTokenSource;
    }

    private static InvalidOperationException RequestTimedOut(int requestTimeoutSeconds, OperationCanceledException operationCanceledException) =>
        new($"Local LLM request timed out after {requestTimeoutSeconds} seconds.", operationCanceledException);

    public async Task<(string Description, string Tags)> AnalyzeImageAsync(string model, int requestTimeoutSeconds, string imageData,
        IReadOnlyList<string>? existingTags = null, CancellationToken cancellationToken = default)
    {
        var visionAnalysisResult = await AnalyzeResultAsync(model, requestTimeoutSeconds, imageData, existingTags, cancellationToken);
        return (visionAnalysisResult.Description, visionAnalysisResult.Tags);
    }

    internal async Task<VisionAnalysisResult> AnalyzeResultAsync(string model, int requestTimeoutSeconds, string imageData,
        IReadOnlyList<string>? existingTags, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSystemPrompt(visionSettings.SystemPrompt);
        using var httpRequestMessage = CreateAnalysisRequest(model, requestTimeoutSeconds, imageData, existingTags);
        using var jsonDocument = await SendAndReadCompletionAsync(httpRequestMessage, requestTimeoutSeconds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!visionSettings.StructuredAnalysis)
        {
            var legacy = ParseAnalysis(jsonDocument);
            return new(legacy.Description, legacy.Tags);
        }
        var visionAnalysisResult = StructuredVision.Parse(jsonDocument.RootElement);
        return EnrichStructuredAnalysis(visionAnalysisResult, model, existingTags, requestTimeoutSeconds);
    }

    private VisionAnalysisResult EnrichStructuredAnalysis(VisionAnalysisResult visionAnalysisResult, string model,
        IReadOnlyList<string>? existingTags, int requestTimeoutSeconds)
    {
        var analysis = visionAnalysisResult.VisionAnalysis! with
        {
            Model = model,
            Endpoint = visionSettings.Endpoint,
            EffectiveSystemPrompt = CreateAnalysisPrompt(existingTags).System,
            MaxTokens = visionSettings.StructuredAnalysisMaxTokens,
            RequestTimeoutSeconds = requestTimeoutSeconds,
            Temperature = visionSettings.AnalysisTemperature,
            UseExistingTags = visionSettings.UseExistingTags,
            SuggestNewTags = visionSettings.SuggestNewTags
        };
        return visionAnalysisResult with { VisionAnalysis = analysis };
    }

    private HttpRequestMessage CreateAnalysisRequest(
        string model, int requestTimeoutSeconds, string imageData, IReadOnlyList<string>? existingTags)
    {
        string systemPrompt;
        string prompt;
        (systemPrompt, prompt) = CreateAnalysisPrompt(existingTags);
        var uri = new Uri(ValidateRequest(model, requestTimeoutSeconds), "chat/completions");
        return CreateAnalysisHttpRequest(uri, model, imageData, systemPrompt, prompt);
    }

    private (string System, string Prompt) CreateAnalysisPrompt(
        IReadOnlyList<string>? existingTags)
    {
        var systemPrompt = visionSettings.BuildImageAnalysisSystemPrompt(existingTags?.Count > 0);
        var shouldIncludeExistingTags = ShouldIncludeExistingTags(existingTags);
        var prompt = "Describe and tag this image.";
        if (visionSettings.StructuredAnalysis)
        {
            prompt += " In this first response, include top-level tags and suggested_tags arrays alongside scene and entities."
                + " Keep scene.booru_tags as descriptive metadata only; gallery assignments belong in the top-level arrays.";
            prompt += shouldIncludeExistingTags
                ? " For tags, select only relevant exact names from Existing tags."
                : " Return tags: []; no existing gallery tags are supplied.";
            prompt += visionSettings.SuggestNewTags
                ? " For suggested_tags, propose useful new gallery tags; exclude names in Existing tags when supplied."
                : " Return suggested_tags: []; new gallery tag suggestions are disabled.";
        }
        if (shouldIncludeExistingTags) prompt += " Existing tags: " + JsonSerializer.Serialize(existingTags!, VisionJson.Default.IReadOnlyListString);
        return (systemPrompt, prompt);
    }

    private bool ShouldIncludeExistingTags(IReadOnlyList<string>? existingTags) =>
        visionSettings.UseExistingTags && existingTags?.Count > 0;

    private HttpRequestMessage CreateAnalysisHttpRequest(
        Uri uri, string model, string imageData, string systemPrompt, string prompt)
    {
        var httpRequestMessage = new HttpRequestMessage(HttpMethod.Post, uri);
        var maxTokens = visionSettings.StructuredAnalysis ? visionSettings.StructuredAnalysisMaxTokens
            : visionSettings.AnalysisMaxTokens;
        httpRequestMessage.Content = CompletionContent(model, visionSettings.AnalysisTemperature, maxTokens,
            systemPrompt, new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = prompt },
                new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = imageData } }));
        return httpRequestMessage;
    }

    private static JsonContent CompletionContent(string model, double temperature, int maxTokens,
        string systemPrompt, JsonNode content) =>
        JsonContent.Create(new JsonObject
        {
            ["model"] = model,
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = content })
        }, VisionJson.Default.JsonObject);

    private static (string Description, string Tags) ParseAnalysis(JsonDocument jsonDocument)
    {
        var description = ReadAnalysisDescription(jsonDocument.RootElement);
        var tags = ReadAnalysisTags(jsonDocument.RootElement);
        if (!HasValidAnalysisContent(description, tags))
            throw new InvalidOperationException("The vision model returned invalid description or tags.");
        return (description!, string.Join(", ", tags.Distinct(StringComparer.OrdinalIgnoreCase)));
    }

    private static string? ReadAnalysisDescription(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("description", out var description) || description.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("The vision model must return description as a string.");
        return description.GetString();
    }

    private static string[] ReadAnalysisTags(JsonElement root)
    {
        if (!root.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The vision model must return tags as an array of strings.");
        return tags.EnumerateArray().Select(tag => tag.ValueKind == JsonValueKind.String ? tag.GetString()!
            : throw new InvalidOperationException("The vision model returned a tag that is not a string.")).ToArray();
    }

    private static bool HasValidAnalysisContent(string? description, string[] tags) =>
        !string.IsNullOrWhiteSpace(description) && description.Length <= 10_000 && tags.Length <= 100
        && tags.All(tag => tag.Length <= 100 && !tag.Contains(','));

    private static async Task<JsonDocument> ReadCompletionAsync(HttpResponseMessage httpResponseMessage, CancellationToken cancellationToken)
    {
        var body = await ReadBoundedResponseTextAsync(httpResponseMessage.Content, MaximumResponseBytes, cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
            throw new InvalidOperationException("The LLM endpoint returned an empty response. Check the model and server logs.");
        JsonDocument parsedDocument;
        try { parsedDocument = JsonDocument.Parse(body); }
        catch (JsonException jsonException) { throw new InvalidOperationException("The LLM endpoint returned an invalid JSON response envelope. Check its server logs.", jsonException); }
        using var jsonDocument = parsedDocument;
        if (jsonDocument.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The LLM endpoint must return a JSON response object.");
        if (!jsonDocument.RootElement.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("The LLM endpoint returned no completion choices.");
        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("The LLM endpoint returned an invalid completion choice.");
        if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() == "length")
            throw new InvalidOperationException("The model reached the response token limit before finishing. Increase the response token limit in LLM settings; reasoning may consume the output budget.");
        if (!choice.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var value) || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException("The model returned empty completion content. Check the server logs and use a model that returns JSON in message.content.");
        var content = value.GetString()!.Trim();
        if (content.StartsWith("```", StringComparison.Ordinal))
        {
            var start = content.IndexOf('\n');
            var end = content.LastIndexOf("```", StringComparison.Ordinal);
            if (start < 0 || end <= start) throw new InvalidOperationException("The model returned an incomplete JSON code block.");
            content = content[(start + 1)..end].Trim();
        }
        if (content.Length == 0) throw new InvalidOperationException("The model returned an empty JSON code block.");
        try { return JsonDocument.Parse(content); }
        catch (JsonException jsonException)
        {
            throw new InvalidOperationException("The model did not return valid JSON. Check its output in the server logs; no suggestion was saved.", jsonException);
        }
    }

    private static async Task<string> ReadBoundedResponseTextAsync(HttpContent httpContent, int maximumBytes, CancellationToken cancellationToken)
    {
        using var memoryStream = await ReadBoundedResponseAsync(httpContent, maximumBytes, cancellationToken);
        using var streamContent = new StreamContent(memoryStream);
        if (httpContent.Headers.TryGetValues("Content-Type", out var contentTypes))
            streamContent.Headers.TryAddWithoutValidation("Content-Type", contentTypes);
        return await streamContent.ReadAsStringAsync(cancellationToken);
    }

    private static async Task<MemoryStream> ReadBoundedResponseAsync(HttpContent httpContent, int maximumBytes, CancellationToken cancellationToken)
    {
        if (httpContent.Headers.ContentLength > maximumBytes)
            throw new InvalidOperationException("The LLM response exceeds the response size limit.");
        var capacity = httpContent.Headers.ContentLength is { } contentLength ? (int)contentLength : 0;
        var memoryStream = new MemoryStream(capacity);
        try
        {
            await using var stream = await httpContent.ReadAsStreamAsync(cancellationToken);
            var responseChunkBytes = new byte[ResponseReadBufferSize];
            while (true)
            {
                var remaining = maximumBytes + 1L - memoryStream.Length;
                var readSize = (int)Math.Min(responseChunkBytes.Length, remaining);
                var bytesRead = await stream.ReadAsync(responseChunkBytes.AsMemory(0, readSize), cancellationToken);
                if (bytesRead == 0) break;
                if (memoryStream.Length + bytesRead > maximumBytes)
                    throw new InvalidOperationException("The LLM response exceeds the response size limit.");
                await memoryStream.WriteAsync(responseChunkBytes.AsMemory(0, bytesRead), cancellationToken);
            }
            memoryStream.Position = 0;
            return memoryStream;
        }
        catch
        {
            await memoryStream.DisposeAsync();
            throw;
        }
    }

}
