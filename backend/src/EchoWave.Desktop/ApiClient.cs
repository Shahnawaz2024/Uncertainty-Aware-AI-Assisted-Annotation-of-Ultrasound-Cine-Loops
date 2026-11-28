using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EchoWaveFrontend;

public sealed class ApiClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = CreateJsonOptions();
    private readonly HttpClient _http;

    public ApiClient(string? baseUrl = null)
    {
        baseUrl ??= Environment.GetEnvironmentVariable("ECHOWAVE_API_URL");
        baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? "http://localhost:5278/api/" : baseUrl;
        if (!baseUrl.EndsWith('/')) baseUrl += "/";
        _http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };
    }

    public UserView? CurrentUser { get; private set; }

    public void SignOut()
    {
        _http.DefaultRequestHeaders.Authorization = null;
        CurrentUser = null;
    }

    public async Task<LoginResponse> SignInAsync(string username, string password, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("auth/login", new { username, password }, Json, ct);
        var login = await ReadAsync<LoginResponse>(response, ct);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        CurrentUser = login.User;
        return login;
    }

    public Task<IReadOnlyList<DatasetView>> GetDatasetsAsync(CancellationToken ct = default) => GetAsync<IReadOnlyList<DatasetView>>("datasets", ct);
    public Task<IReadOnlyList<UserView>> GetUsersAsync(CancellationToken ct = default) => GetAsync<IReadOnlyList<UserView>>("users", ct);
    public Task<IReadOnlyList<TaskView>> GetTasksAsync(CancellationToken ct = default) => GetAsync<IReadOnlyList<TaskView>>("tasks", ct);
    public Task<LoopView> GetLoopAsync(Guid id, CancellationToken ct = default) => GetAsync<LoopView>($"cine-loops/{id}", ct);
    public Task<IReadOnlyList<FrameView>> GetFramesAsync(Guid id, CancellationToken ct = default) => GetAsync<IReadOnlyList<FrameView>>($"cine-loops/{id}/frames", ct);

    public Task<DatasetView> CreateDatasetAsync(string name) =>
        SendAsync<DatasetView>(HttpMethod.Post, "datasets", JsonContent.Create(new { name }, options: Json), default);

    public async Task<LoopView> UploadLoopAsync(Guid datasetId, string path)
    {
        using var content = new MultipartFormDataContent();
        using var stream = System.IO.File.OpenRead(path);
        content.Add(new StreamContent(stream), "files", System.IO.Path.GetFileName(path));
        return await SendAsync<LoopView>(HttpMethod.Post, $"datasets/{datasetId}/cine-loops", content, default);
    }

    public Task<TaskView> CreateTaskAsync(Guid datasetId, string name, string targetStructure,
        Guid annotatorId, Guid reviewerId, double? thresholdOverride, IReadOnlyList<Guid> loopIds) =>
        SendAsync<TaskView>(HttpMethod.Post, "tasks", JsonContent.Create(new
        {
            datasetId, name, targetStructure, annotationType = "Mask", annotatorId, reviewerId, thresholdOverride, loopIds
        }, options: Json), default);

    public Task<LoopView> OpenLoopAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<LoopView>(HttpMethod.Post, $"cine-loops/{id}/open", null, ct);

    public Task<LoopView> SaveAnchorsAsync(Guid id, IReadOnlyCollection<int> anchors, CancellationToken ct = default) =>
        SendAsync<LoopView>(HttpMethod.Put, $"cine-loops/{id}/anchors", JsonContent.Create(new { anchors }, options: Json), ct);

    public Task<JobView> StartPropagationAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<JobView>(HttpMethod.Post, $"cine-loops/{id}/propagation-jobs", null, ct, idempotent: true);

    public Task<JobView> GetPropagationJobAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<JobView>($"propagation-jobs/{id}", ct);

    public Task<JobView> CancelPropagationJobAsync(Guid id) =>
        SendAsync<JobView>(HttpMethod.Delete, $"propagation-jobs/{id}", null, default);

    public Task<IReadOnlyList<ReturnedReview>> GetReturnsAsync(Guid id) =>
        GetAsync<IReadOnlyList<ReturnedReview>>($"cine-loops/{id}/returns", default);

    public Task<VersionView> SubmitAsync(Guid id, CancellationToken ct = default) =>
        SendAsync<VersionView>(HttpMethod.Post, $"cine-loops/{id}/submissions", null, ct, idempotent: true);

    public Task<ReviewQueueView> GetReviewQueueAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<ReviewQueueView>($"cine-loops/{id}/review-queue", ct);

    public Task<ReviewCompleteness> GetCompletenessAsync(Guid id) =>
        GetAsync<ReviewCompleteness>($"cine-loops/{id}/completeness", default);

    public Task<IReadOnlyList<VersionView>> GetVersionsAsync(Guid id) =>
        GetAsync<IReadOnlyList<VersionView>>($"cine-loops/{id}/versions", default);

    public Task<InferenceStatus> GetInferenceStatusAsync() =>
        GetAsync<InferenceStatus>("propagation-service/status", default);

    public Task<AnchorSuggestions> GetAnchorSuggestionsAsync(Guid id) =>
        GetAsync<AnchorSuggestions>($"cine-loops/{id}/anchor-proposal", default);

    public Task<VersionView> ApproveAsync(Guid id) =>
        SendAsync<VersionView>(HttpMethod.Post, $"cine-loops/{id}/approval", null, default, idempotent: true);

    public Task<ReturnedReview> ReturnAsync(Guid id, string reason) =>
        SendAsync<ReturnedReview>(HttpMethod.Post, $"cine-loops/{id}/returns",
            JsonContent.Create(new { reason }, options: Json), default, idempotent: true);

    public Task<ExportJob> CreateExportAsync(IReadOnlyList<Guid> loopIds) =>
        SendAsync<ExportJob>(HttpMethod.Post, "export-jobs",
            JsonContent.Create(new { loopIds }, options: Json), default, idempotent: true);

    public Task<byte[]> DownloadExportAsync(Guid id) => _http.GetByteArrayAsync($"export-jobs/{id}/file");

    public Task<DecisionView> AcceptFrameAsync(Guid id, int frame, CancellationToken ct = default) =>
        SendAsync<DecisionView>(HttpMethod.Post, $"cine-loops/{id}/frames/{frame}/decision",
            JsonContent.Create(new { decision = "accept" }, options: Json), ct, idempotent: true);

    public Task<JobView> RejectFrameAsync(Guid id, int frame, CancellationToken ct = default) =>
        SendAsync<JobView>(HttpMethod.Post, $"cine-loops/{id}/frames/{frame}/decision",
            JsonContent.Create(new { decision = "reject" }, options: Json), ct, idempotent: true);

    public async Task<DecisionView> CorrectFrameAsync(Guid id, int frame, byte[] png, CancellationToken ct = default)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent("correct"), "decision");
        using var mask = new ByteArrayContent(png);
        mask.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        content.Add(mask, "mask", "correction.png");
        return await SendAsync<DecisionView>(HttpMethod.Post, $"cine-loops/{id}/frames/{frame}/decision", content, ct, idempotent: true);
    }

    public async Task<SavedMask> SaveMaskAsync(Guid loopId, int frame, byte[] png, CancellationToken ct = default)
    {
        using var content = new ByteArrayContent(png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return await SendAsync<SavedMask>(HttpMethod.Put, $"cine-loops/{loopId}/frames/{frame}/mask", content, ct);
    }

    public async Task<byte[]> GetFrameImageAsync(Guid loopId, int frame, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"cine-loops/{loopId}/frames/{frame}/image", ct);
        if (!response.IsSuccessStatusCode)
            throw new ApiException(await response.Content.ReadAsStringAsync(ct), response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<byte[]?> TryGetFrameMaskAsync(Guid loopId, int frame, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"cine-loops/{loopId}/frames/{frame}/mask", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw new ApiException(await response.Content.ReadAsStringAsync(ct), response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string route, HttpContent? content, CancellationToken ct, bool idempotent = false)
    {
        using var request = new HttpRequestMessage(method, route) { Content = content };
        if (idempotent)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", $"desktop-{Guid.NewGuid():N}");
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<T>(response, ct);
    }

    private async Task<T> GetAsync<T>(string route, CancellationToken ct)
    {
        using var response = await _http.GetAsync(route, ct);
        return await ReadAsync<T>(response, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            try
            {
                var error = JsonSerializer.Deserialize<ErrorBody>(body, Json);
                throw new ApiException(error?.Message ?? body, response.StatusCode, error?.Code);
            }
            catch (JsonException)
            {
                throw new ApiException(body, response.StatusCode);
            }
        }

        var value = await response.Content.ReadFromJsonAsync<T>(Json, ct);
        if (value is null) throw new InvalidOperationException("The API returned an empty response.");
        return value;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public void Dispose() => _http.Dispose();
}

public sealed class ApiException(string message, System.Net.HttpStatusCode statusCode, string? code = null) : Exception(message)
{
    public System.Net.HttpStatusCode StatusCode { get; } = statusCode;
    public string? Code { get; } = code;
}
