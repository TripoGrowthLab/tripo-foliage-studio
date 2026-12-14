using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using TripoFoliage.Core.Domain;

namespace TripoFoliage.Core.Api
{
    public interface ITripoApiClient
    {
        TripoRegion Region { get; }
        Task<TripoBalanceData> GetBalanceAsync(CancellationToken ct);
        Task<string> UploadImageAsync(string fileName, byte[] bytes, string mimeType, CancellationToken ct);
        Task<string> CreateImageToImageAsync(ImageToImageRequest request, CancellationToken ct);
        Task<string> CreateImageToModelAsync(ImageToModelRequest request, CancellationToken ct);
        Task<TripoTaskDetailData> GetTaskAsync(string taskId, CancellationToken ct);
        Task<byte[]> DownloadArtifactAsync(string signedUrl, CancellationToken ct);
        Task<IReadOnlyList<TripoUsageHistoryItem>> ListAllUsageHistoryAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct);
    }

    public sealed class TripoApiClientOptions
    {
        public TripoRegion Region { get; set; } = TripoRegion.Global;
        public string ApiKey { get; set; } = string.Empty;
        public int MaxImage2DConcurrency { get; set; } = 1; // Tripo default image pool = 1
        public int MaxModel3DConcurrency { get; set; } = 3;
        public int Max429Retries { get; set; } = 3;
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);
    }

    public sealed class TripoApiClient : ITripoApiClient, IDisposable
    {
        private static readonly HashSet<string> AllowedTransparent2DModels = new HashSet<string>(StringComparer.Ordinal)
        {
            "chat_image_2.5_flare",
            "chat_image_2.5_sunburst"
        };

        private static readonly HashSet<string> Allowed3DModels = new HashSet<string>(StringComparer.Ordinal)
        {
            "v3.1-20260211",
            "P2-20260801"
        };

        private readonly TripoApiClientOptions _options;
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly string _baseUrl;
        private readonly SemaphoreSlim _image2DPool;
        private readonly SemaphoreSlim _model3DPool;

        public TripoRegion Region => _options.Region;
        public string BaseUrl => _baseUrl;

        public TripoApiClient(TripoApiClientOptions options, HttpMessageHandler? customHandler = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.ApiKey))
                throw new ArgumentException("TRIPO_API_KEY is required.", nameof(options));

            _baseUrl = options.Region == TripoRegion.China
                ? "https://openapi.tripo3d.com/v3"
                : "https://openapi.tripo3d.ai/v3";

            _http = customHandler != null ? new HttpClient(customHandler, disposeHandler: false) : new HttpClient();
            _ownsHttp = true;
            _http.Timeout = options.RequestTimeout;
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

            _image2DPool = new SemaphoreSlim(Math.Max(1, options.MaxImage2DConcurrency));
            _model3DPool = new SemaphoreSlim(Math.Max(1, options.MaxModel3DConcurrency));
        }

        public static void ValidateImageToImagePreflight(ImageToImageRequest req)
        {
            if (req == null) throw new ArgumentNullException(nameof(req));
            if (!AllowedTransparent2DModels.Contains(req.Model))
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter,
                    $"Model '{req.Model}' does not support native transparent background in v0.1. Allowed: {string.Join(", ", AllowedTransparent2DModels)}.");
            if (string.IsNullOrWhiteSpace(req.InputFileToken))
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "InputFileToken is required.");
            if (string.IsNullOrWhiteSpace(req.Prompt) || req.Prompt.Trim().Length > 1800)
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "Prompt is required and must be <= 1800 characters.");
            if (req.Background == "transparent" && !string.Equals(req.OutputFormat, "png", StringComparison.OrdinalIgnoreCase))
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "background='transparent' requires output_format='png'.");
            if (string.IsNullOrWhiteSpace(req.ExternalTaskId) || req.ExternalTaskId.Length > 64)
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "external_task_id is required and must be <= 64 chars.");
        }

        public static void ValidateImageToModelPreflight(ImageToModelRequest req)
        {
            if (req == null) throw new ArgumentNullException(nameof(req));
            if (!Allowed3DModels.Contains(req.Model))
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter,
                    $"Unsupported 3D wire model '{req.Model}'. Allowed: {string.Join(", ", Allowed3DModels)}.");
            if (string.IsNullOrWhiteSpace(req.InputFileToken))
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "InputFileToken is required.");
            if (req.Model == "v3.1-20260211")
            {
                if (req.SmartLowPoly && (req.FaceLimit < 500 || req.FaceLimit > 20000))
                    throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "v3.1 smart_low_poly face_limit must be in [500, 20000].");
            }
            else if (req.Model == "P2-20260801")
            {
                if (req.SmartLowPoly)
                    throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "P2-20260801 does not support smart_low_poly.");
                if (req.FaceLimit < 48 || req.FaceLimit > 50000)
                    throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "P2-20260801 face_limit must be in [48, 50000].");
            }
            if (string.IsNullOrWhiteSpace(req.ExternalTaskId) || req.ExternalTaskId.Length > 64)
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "external_task_id is required and must be <= 64 chars.");
        }

        public Task<TripoBalanceData> GetBalanceAsync(CancellationToken ct)
        {
            return SendJsonAsync<TripoBalanceData>(HttpMethod.Get, "/account/balance", null, retryOn429: true, ct);
        }

        public async Task<string> UploadImageAsync(string fileName, byte[] bytes, string mimeType, CancellationToken ct)
        {
            if (bytes == null || bytes.Length == 0)
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "Image payload is empty.");
            if (bytes.Length > 20 * 1024 * 1024)
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "Image exceeds Tripo 20 MB limit.");
            if (!string.Equals(mimeType, "image/png", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                throw new TripoApiException(400, 1004, TripoErrorCategory.InvalidParameter, "Only PNG and JPEG uploads are allowed.");

            using var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(bytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
            content.Add(fileContent, "file", fileName);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/files") { Content = content };
            var data = await ExecuteRequestAsync<TripoUploadData>(req, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(data.FileToken))
                throw new TripoApiException(500, null, TripoErrorCategory.Unknown, "Upload succeeded without file_token.");
            return data.FileToken;
        }

        public async Task<string> CreateImageToImageAsync(ImageToImageRequest request, CancellationToken ct)
        {
            ValidateImageToImagePreflight(request);
            await _image2DPool.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var payload = new Dictionary<string, object>
                {
                    ["model"] = request.Model,
                    ["input"] = request.InputFileToken,
                    ["prompt"] = request.Prompt.Trim(),
                    ["size"] = request.Size,
                    ["quality"] = request.Quality,
                    ["background"] = request.Background,
                    ["output_format"] = request.OutputFormat,
                    ["external_task_id"] = request.ExternalTaskId
                };
                if (!string.IsNullOrWhiteSpace(request.NegativePrompt))
                    payload["negative_prompt"] = request.NegativePrompt!.Trim();

                var data = await SendJsonAsync<TripoCreateTaskData>(HttpMethod.Post, "/generation/image-to-image", payload, retryOn429: true, ct).ConfigureAwait(false);
                return data.TaskId;
            }
            finally
            {
                _image2DPool.Release();
            }
        }

        public async Task<string> CreateImageToModelAsync(ImageToModelRequest request, CancellationToken ct)
        {
            ValidateImageToModelPreflight(request);
            await _model3DPool.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var payload = new Dictionary<string, object>
                {
                    ["model"] = request.Model,
                    ["input"] = request.InputFileToken,
                    ["face_limit"] = request.FaceLimit,
                    ["texture"] = request.Texture,
                    ["pbr"] = request.Pbr,
                    ["texture_version"] = request.TextureVersion,
                    ["texture_quality"] = request.TextureQuality,
                    ["delight"] = request.Delight,
                    ["external_task_id"] = request.ExternalTaskId
                };
                if (request.Model == "v3.1-20260211")
                    payload["smart_low_poly"] = request.SmartLowPoly;
                if (request.Model == "P2-20260801")
                    payload["quad"] = false; // Always GLB in v0.1

                var data = await SendJsonAsync<TripoCreateTaskData>(HttpMethod.Post, "/generation/image-to-model", payload, retryOn429: true, ct).ConfigureAwait(false);
                return data.TaskId;
            }
            finally
            {
                _model3DPool.Release();
            }
        }

        public Task<TripoTaskDetailData> GetTaskAsync(string taskId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                throw new ArgumentException("taskId is required.", nameof(taskId));
            return SendJsonAsync<TripoTaskDetailData>(HttpMethod.Get, $"/tasks/{Uri.EscapeDataString(taskId)}", null, retryOn429: true, ct);
        }

        public async Task<byte[]> DownloadArtifactAsync(string signedUrl, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(signedUrl))
                throw new ArgumentException("signedUrl is required.", nameof(signedUrl));

            using var req = new HttpRequestMessage(HttpMethod.Get, signedUrl);
            // Do NOT send Tripo Bearer header to pre-signed CDN URLs
            req.Headers.Authorization = null;
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new TripoApiException((int)resp.StatusCode, null, TripoErrorClassifier.Classify((int)resp.StatusCode, null),
                    $"Artifact download failed with HTTP {(int)resp.StatusCode}.");
            }
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<TripoUsageHistoryItem>> ListAllUsageHistoryAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken ct)
        {
            var results = new List<TripoUsageHistoryItem>();
            string? cursor = null;
            string startStr = Uri.EscapeDataString(startUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            string endStr = Uri.EscapeDataString(endUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

            for (int page = 0; page < 20; page++)
            {
                var path = $"/account/usage/history?start_time={startStr}&end_time={endStr}&page_size=50";
                if (!string.IsNullOrEmpty(cursor))
                    path += "&cursor=" + Uri.EscapeDataString(cursor);

                var data = await SendJsonAsync<TripoUsageHistoryPage>(HttpMethod.Get, path, null, retryOn429: true, ct).ConfigureAwait(false);
                if (data.Items != null) results.AddRange(data.Items);
                if (!data.HasMore || string.IsNullOrEmpty(data.NextCursor)) break;
                cursor = data.NextCursor;
            }
            return results;
        }

        private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? payload, bool retryOn429, CancellationToken ct)
        {
            int attempts = retryOn429 ? Math.Max(1, _options.Max429Retries + 1) : 1;
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                using var req = new HttpRequestMessage(method, $"{_baseUrl}{path}");
                if (payload != null)
                {
                    var json = JsonConvert.SerializeObject(payload);
                    req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }

                try
                {
                    return await ExecuteRequestAsync<T>(req, ct).ConfigureAwait(false);
                }
                catch (TripoApiException ex) when (retryOn429 && ex.Category == TripoErrorCategory.RateOrConcurrencyLimit && attempt < attempts)
                {
                    int waitSec = ex.RetryAfterSeconds ?? Math.Min(2 * attempt, 10);
                    await Task.Delay(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false);
                }
            }

            throw new InvalidOperationException("Unreachable retry exit.");
        }

        private async Task<T> ExecuteRequestAsync<T>(HttpRequestMessage req, CancellationToken ct)
        {
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new TripoApiException(0, null, TripoErrorCategory.NetworkOrTimeout, "HTTP request timed out.", inner: ex);
            }
            catch (HttpRequestException ex)
            {
                throw new TripoApiException(0, null, TripoErrorCategory.NetworkOrTimeout, $"Network error: {ex.Message}", inner: ex);
            }

            using (resp)
            {
                int status = (int)resp.StatusCode;
                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                int? retryAfter = null;
                if (resp.Headers.RetryAfter?.Delta != null)
                    retryAfter = (int)Math.Ceiling(resp.Headers.RetryAfter.Delta.Value.TotalSeconds);

                TripoEnvelope<T>? env = null;
                try
                {
                    env = JsonConvert.DeserializeObject<TripoEnvelope<T>>(body);
                }
                catch
                {
                    // Non-JSON proxy/gateway response
                }

                if (!resp.IsSuccessStatusCode || env == null || env.Code != 0)
                {
                    int? apiCode = env?.Code != 0 ? env?.Code : (int?)null;
                    var cat = TripoErrorClassifier.Classify(status, apiCode);
                    string msg = env?.Message ?? $"HTTP {status}: {body.Substring(0, Math.Min(body.Length, 240))}";
                    throw new TripoApiException(status, apiCode, cat, msg, env?.RequestId, retryAfter);
                }

                if (env.Data == null)
                    throw new TripoApiException(status, env.Code, TripoErrorCategory.Unknown, "Tripo API returned code=0 with null data.", env.RequestId);

                return env.Data;
            }
        }

        public void Dispose()
        {
            if (_ownsHttp) _http.Dispose();
            _image2DPool.Dispose();
            _model3DPool.Dispose();
        }
    }
}
