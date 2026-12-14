using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TripoFoliage.Core.Api;
using TripoFoliage.Core.Domain;
using Xunit;

namespace TripoFoliage.Core.Tests
{
    internal sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;
        public List<string> RequestedUris { get; } = new List<string>();

        public MockHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add($"{request.Method} {request.RequestUri}");
            return _responder(request);
        }
    }

    public sealed class TripoApiClientTests
    {
        [Fact]
        public async Task BalanceAndHttp403Code2010_AreClassifiedAccurately()
        {
            var handler = new MockHttpHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/v3/account/balance"))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"code\":0,\"status\":\"success\",\"data\":{\"balance\":125.50,\"frozen\":10.00,\"currency\":\"USD\",\"balance_amount\":\"1.25\",\"frozen_amount\":\"0.10\"}}",
                            Encoding.UTF8, "application/json")
                    });
                }

                // HTTP 403 with code 2010 = InsufficientBalance (NOT AuthError!)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        "{\"code\":2010,\"status\":\"error\",\"message\":\"Insufficient credits for key tsk_secret1234567890\"}",
                        Encoding.UTF8, "application/json")
                });
            });

            using var client = new TripoApiClient(new TripoApiClientOptions
            {
                Region = TripoRegion.Global,
                ApiKey = "tsk_secret1234567890"
            }, handler);

            var bal = await client.GetBalanceAsync(CancellationToken.None);
            Assert.Equal(125.50m, bal.Balance);
            Assert.Equal(1.25m, bal.BalanceAmountUsd);
            Assert.Contains("GET https://openapi.tripo3d.ai/v3/account/balance", handler.RequestedUris);

            var ex = await Assert.ThrowsAsync<TripoApiException>(() => client.CreateImageToImageAsync(new ImageToImageRequest
            {
                InputFileToken = "file_123",
                Prompt = "botanical sheet",
                ExternalTaskId = "job-1"
            }, CancellationToken.None));

            Assert.Equal(403, ex.HttpStatus);
            Assert.Equal(2010, ex.ApiCode);
            Assert.Equal(TripoErrorCategory.InsufficientBalance, ex.Category);
            Assert.True(ex.IsConfirmedNotSubmitted);
            // Secret redaction check
            Assert.DoesNotContain("tsk_secret1234567890", ex.Message);
            Assert.Contains("tsk_***7890", ex.Message);
        }

        [Fact]
        public async Task Http429Code2000_RetriesAutomaticallyAndSucceeds()
        {
            int calls = 0;
            var handler = new MockHttpHandler(_ =>
            {
                calls++;
                if (calls == 1)
                {
                    var resp = new HttpResponseMessage((HttpStatusCode)429)
                    {
                        Content = new StringContent("{\"code\":2000,\"status\":\"error\",\"message\":\"Concurrency limit\"}", Encoding.UTF8, "application/json")
                    };
                    resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(0));
                    return Task.FromResult(resp);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"code\":0,\"status\":\"success\",\"data\":{\"task_id\":\"tid_ok\"}}", Encoding.UTF8, "application/json")
                });
            });

            using var client = new TripoApiClient(new TripoApiClientOptions
            {
                Region = TripoRegion.China,
                ApiKey = "tsk_test_key_0001",
                Max429Retries = 2
            }, handler);

            string tid = await client.CreateImageToModelAsync(new ImageToModelRequest
            {
                InputFileToken = "file_head",
                ExternalTaskId = "job-3d-1"
            }, CancellationToken.None);

            Assert.Equal("tid_ok", tid);
            Assert.Equal(2, calls);
            Assert.Contains("POST https://openapi.tripo3d.com/v3/generation/image-to-model", handler.RequestedUris);
        }

        [Fact]
        public void Preflight_RejectsUnsupportedModelsAndInvalidCombinations()
        {
            // Non-transparent banana2 rejected in v0.1
            Assert.Throws<TripoApiException>(() => TripoApiClient.ValidateImageToImagePreflight(new ImageToImageRequest
            {
                Model = "banana2",
                InputFileToken = "file_1",
                Prompt = "test",
                ExternalTaskId = "job-1"
            }));

            // P2 + smart_low_poly rejected locally
            Assert.Throws<TripoApiException>(() => TripoApiClient.ValidateImageToModelPreflight(new ImageToModelRequest
            {
                Model = "P2-20260801",
                InputFileToken = "file_1",
                SmartLowPoly = true,
                FaceLimit = 600,
                ExternalTaskId = "job-2"
            }));

            // v3.1 smart_low_poly face_limit < 500 rejected locally
            Assert.Throws<TripoApiException>(() => TripoApiClient.ValidateImageToModelPreflight(new ImageToModelRequest
            {
                Model = "v3.1-20260211",
                InputFileToken = "file_1",
                SmartLowPoly = true,
                FaceLimit = 200,
                ExternalTaskId = "job-3"
            }));
        }
    }
}
