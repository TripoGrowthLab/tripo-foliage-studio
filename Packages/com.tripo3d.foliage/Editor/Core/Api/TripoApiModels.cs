using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using TripoFoliage.Core.Domain;

namespace TripoFoliage.Core.Api
{
    public enum TripoErrorCategory
    {
        None,
        AuthError,              // code 2 / 1002
        InsufficientBalance,    // code 2010 (HTTP 403!)
        Forbidden,              // code 1005
        InvalidParameter,       // code 1004
        ContentPolicyViolation, // code 2008
        RateOrConcurrencyLimit, // code 1007 / 2000 (HTTP 429) - confirmed NOT created
        ServiceUnavailable,     // code 1008 (HTTP 503) / 5xx - outcome unknown on POST
        NetworkOrTimeout,       // transport failure - outcome unknown on POST
        Unknown
    }

    public sealed class TripoApiException : Exception
    {
        public int HttpStatus { get; }
        public int? ApiCode { get; }
        public TripoErrorCategory Category { get; }
        public string? RequestId { get; }
        public int? RetryAfterSeconds { get; }
        public bool IsConfirmedNotSubmitted =>
            Category == TripoErrorCategory.AuthError ||
            Category == TripoErrorCategory.InsufficientBalance ||
            Category == TripoErrorCategory.Forbidden ||
            Category == TripoErrorCategory.InvalidParameter ||
            Category == TripoErrorCategory.ContentPolicyViolation ||
            Category == TripoErrorCategory.RateOrConcurrencyLimit;

        public TripoApiException(
            int httpStatus,
            int? apiCode,
            TripoErrorCategory category,
            string message,
            string? requestId = null,
            int? retryAfterSeconds = null,
            Exception? inner = null)
            : base(SecretRedactor.Redact(message), inner)
        {
            HttpStatus = httpStatus;
            ApiCode = apiCode;
            Category = category;
            RequestId = requestId;
            RetryAfterSeconds = retryAfterSeconds;
        }
    }

    public static class TripoErrorClassifier
    {
        public static TripoErrorCategory Classify(int httpStatus, int? apiCode)
        {
            // Primary discriminator: Tripo JSON `code` (HTTP 403 carries BOTH 2010 InsufficientBalance and 1005 Forbidden!)
            if (apiCode.HasValue)
            {
                switch (apiCode.Value)
                {
                    case 2:
                    case 1002: return TripoErrorCategory.AuthError;
                    case 2010: return TripoErrorCategory.InsufficientBalance;
                    case 1005: return TripoErrorCategory.Forbidden;
                    case 1004: return TripoErrorCategory.InvalidParameter;
                    case 2008: return TripoErrorCategory.ContentPolicyViolation;
                    case 1007:
                    case 2000: return TripoErrorCategory.RateOrConcurrencyLimit;
                    case 1008: return TripoErrorCategory.ServiceUnavailable;
                }
            }

            if (httpStatus == 401) return TripoErrorCategory.AuthError;
            if (httpStatus == 403) return TripoErrorCategory.Forbidden;
            if (httpStatus == 400) return TripoErrorCategory.InvalidParameter;
            if (httpStatus == 429) return TripoErrorCategory.RateOrConcurrencyLimit;
            if (httpStatus >= 500) return TripoErrorCategory.ServiceUnavailable;
            return TripoErrorCategory.Unknown;
        }
    }

    public static class SecretRedactor
    {
        private static readonly Regex KeyRegex = new Regex(@"tsk_[A-Za-z0-9_\-]{6,}", RegexOptions.Compiled);

        public static string Redact(string? text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return KeyRegex.Replace(text!, m =>
            {
                var v = m.Value;
                return v.Length > 8 ? $"tsk_***{v.Substring(v.Length - 4)}" : "tsk_***";
            });
        }
    }

    public sealed class TripoEnvelope<T>
    {
        [JsonProperty("code")] public int Code { get; set; }
        [JsonProperty("status")] public string Status { get; set; } = string.Empty;
        [JsonProperty("message")] public string? Message { get; set; }
        [JsonProperty("suggestion")] public string? Suggestion { get; set; }
        [JsonProperty("request_id")] public string? RequestId { get; set; }
        [JsonProperty("data")] public T? Data { get; set; }
    }

    public sealed class TripoBalanceData
    {
        [JsonProperty("balance")] public decimal Balance { get; set; }
        [JsonProperty("frozen")] public decimal Frozen { get; set; }
        [JsonProperty("currency")] public string Currency { get; set; } = "USD";
        [JsonProperty("balance_amount")] public string BalanceAmountRaw { get; set; } = "0.00";
        [JsonProperty("frozen_amount")] public string FrozenAmountRaw { get; set; } = "0.00";

        [JsonIgnore]
        public decimal BalanceAmountUsd =>
            decimal.TryParse(BalanceAmountRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : Balance * 0.01m;
    }

    public sealed class TripoUploadData
    {
        [JsonProperty("file_token")] public string FileToken { get; set; } = string.Empty;
    }

    public sealed class TripoCreateTaskData
    {
        [JsonProperty("type")] public string Type { get; set; } = string.Empty;
        [JsonProperty("status")] public string Status { get; set; } = string.Empty;
        [JsonProperty("task_id")] public string TaskId { get; set; } = string.Empty;
    }

    public sealed class TripoTaskOutputData
    {
        // Verified exact Phase 0 keys:
        [JsonProperty("generated_image_url")] public string? GeneratedImageUrl { get; set; }
        [JsonProperty("model_url")] public string? ModelUrl { get; set; }
        [JsonProperty("rendered_image_url")] public string? RenderedImageUrl { get; set; }
    }

    public sealed class TripoTaskDetailData
    {
        [JsonProperty("task_id")] public string TaskId { get; set; } = string.Empty;
        [JsonProperty("type")] public string Type { get; set; } = string.Empty;
        [JsonProperty("status")] public string Status { get; set; } = string.Empty;
        [JsonProperty("progress")] public int? Progress { get; set; }
        [JsonProperty("external_task_id")] public string? ExternalTaskId { get; set; }
        [JsonProperty("credits_consumed")] public decimal? CreditsConsumed { get; set; }
        [JsonProperty("cost_amount")] public string? CostAmountRaw { get; set; }
        [JsonProperty("currency")] public string? Currency { get; set; }
        [JsonProperty("files_expire_at")] public DateTimeOffset? FilesExpireAtUtc { get; set; }
        [JsonProperty("files_expired")] public bool FilesExpired { get; set; }
        [JsonProperty("output")] public TripoTaskOutputData? Output { get; set; }

        [JsonIgnore]
        public decimal? CostAmountDecimal =>
            decimal.TryParse(CostAmountRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : (CreditsConsumed.HasValue ? CreditsConsumed.Value * 0.01m : (decimal?)null);
    }

    public sealed class TripoUsageHistoryItem
    {
        [JsonProperty("type")] public string Type { get; set; } = string.Empty;
        [JsonProperty("status")] public string Status { get; set; } = string.Empty;
        [JsonProperty("currency")] public string Currency { get; set; } = "USD";
        [JsonProperty("task_id")] public string TaskId { get; set; } = string.Empty;
        [JsonProperty("model_version")] public string ModelVersion { get; set; } = string.Empty;
        [JsonProperty("created_at")] public DateTimeOffset CreatedAtUtc { get; set; }
        [JsonProperty("completed_at")] public DateTimeOffset? CompletedAtUtc { get; set; }
        [JsonProperty("credits_consumed")] public decimal CreditsConsumed { get; set; }
        [JsonProperty("cost_amount")] public string? CostAmountRaw { get; set; }
        [JsonProperty("external_task_id")] public string? ExternalTaskId { get; set; }

        [JsonIgnore]
        public decimal? CostAmountDecimal =>
            decimal.TryParse(CostAmountRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : CreditsConsumed * 0.01m;
    }

    public sealed class TripoUsageHistoryPage
    {
        [JsonProperty("items")] public List<TripoUsageHistoryItem> Items { get; set; } = new List<TripoUsageHistoryItem>();
        [JsonProperty("has_more")] public bool HasMore { get; set; }
        [JsonProperty("next_cursor")] public string? NextCursor { get; set; }
    }

    public sealed class ImageToImageRequest
    {
        public string Model { get; set; } = "chat_image_2.5_flare";
        public string InputFileToken { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
        public string? NegativePrompt { get; set; }
        public string Size { get; set; } = "2048x2048";
        public string Quality { get; set; } = "medium";
        public string Background { get; set; } = "transparent";
        public string OutputFormat { get; set; } = "png";
        public string ExternalTaskId { get; set; } = string.Empty;
    }

    public sealed class ImageToModelRequest
    {
        public string Model { get; set; } = "v3.1-20260211";
        public string InputFileToken { get; set; } = string.Empty;
        public bool SmartLowPoly { get; set; } = true;
        public int FaceLimit { get; set; } = 850;
        public bool Texture { get; set; } = true;
        public bool Pbr { get; set; } = false;
        public string TextureVersion { get; set; } = "v3.5-20260815";
        public string TextureQuality { get; set; } = "standard";
        public bool Delight { get; set; } = true;
        public string ExternalTaskId { get; set; } = string.Empty;
    }
}
