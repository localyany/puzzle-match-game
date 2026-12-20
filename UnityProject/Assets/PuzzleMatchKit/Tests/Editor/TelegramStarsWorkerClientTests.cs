using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

using NUnit.Framework;

using UnityEngine;

using GameVanilla.Game.Telegram;

namespace GameVanilla.Game.Telegram.Tests
{
    [TestFixture]
    public sealed class TelegramStarsWorkerClientTests
    {
        private const string OrderId = "3f2b0c1e-5a7d-4e8c-9f10-123456789abc";

        private static string PaidJson(
            string orderId = "\"" + OrderId + "\"",
            string productId = "\"coins_150\"",
            string grant = "{\"type\":\"coins\",\"amount\":150}",
            string currency = "\"XTR\"",
            string priceStars = "1",
            string status = "\"paid\"")
        {
            var parts = new List<string>();
            if (orderId != null) parts.Add("\"orderId\":" + orderId);
            if (productId != null) parts.Add("\"productId\":" + productId);
            if (grant != null) parts.Add("\"grant\":" + grant);
            if (currency != null) parts.Add("\"currency\":" + currency);
            if (priceStars != null) parts.Add("\"priceStars\":" + priceStars);
            if (status != null) parts.Add("\"status\":" + status);
            return "{\"order\":{" + string.Join(",", parts) + "}}";
        }

        [Test]
        public void ParsePaidResponse_ReturnsValidatedPaidOrder()
        {
            var json = "{\"order\":{\"orderId\":\"" + OrderId + "\",\"productId\":\"coins_150\"," +
                       "\"grant\":{\"type\":\"coins\",\"amount\":150},\"currency\":\"XTR\"," +
                       "\"priceStars\":1,\"status\":\"paid\",\"invoiceState\":\"created\"," +
                       "\"createdAt\":1699999900,\"paidAt\":1700000000,\"deliveredAt\":null}}";

            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200, json);

            Assert.AreEqual(TelegramStarsWorkerStatus.Paid, result.Status, result.Error);
            Assert.IsTrue(result.IsPaid);
            Assert.IsTrue(result.HasValidStatusResponse);
            Assert.AreEqual(200, result.HttpStatusCode);
            Assert.AreEqual(OrderId, result.OrderId);
            Assert.AreEqual("paid", result.OrderStatus);
            Assert.IsNull(result.Error);
            Assert.NotNull(result.PaidOrder);
            Assert.AreEqual(OrderId, result.PaidOrder.OrderId);
            Assert.AreEqual("coins_150", result.PaidOrder.ProductId);
            Assert.AreEqual("XTR", result.PaidOrder.Currency);
            Assert.AreEqual(1, result.PaidOrder.PriceStars);
            Assert.AreEqual("coins", result.PaidOrder.GrantType);
            Assert.AreEqual(150, result.PaidOrder.GrantAmount);
            Assert.AreEqual("paid", result.PaidOrder.Status);
        }

        [Test]
        public void FailedFactory_WithPaidStatus_ReturnsUnexpectedError()
        {
            var failedFactory = typeof(TelegramStarsWorkerResult).GetMethod(
                "Failed", BindingFlags.Static | BindingFlags.NonPublic);

            Assert.NotNull(failedFactory);

            var result = (TelegramStarsWorkerResult)failedFactory.Invoke(null, new object[]
            {
                TelegramStarsWorkerStatus.Paid,
                OrderId,
                200,
                null
            });

            Assert.AreEqual(TelegramStarsWorkerStatus.UnexpectedError, result.Status);
            Assert.IsFalse(result.IsPaid);
            Assert.IsNull(result.PaidOrder);
        }

        [TestCase("coins_150", 150, 1)]
        [TestCase("coins_400", 400, 2)]
        [TestCase("coins_950", 950, 3)]
        [TestCase("coins_1200", 1200, 5)]
        [TestCase("coins_3600", 3600, 8)]
        public void ParsePaidResponse_AcceptsEveryWorkerCatalogProduct(string productId, int amount, int priceStars)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200, PaidJson(
                productId: "\"" + productId + "\"",
                grant: "{\"type\":\"coins\",\"amount\":" + amount + "}",
                priceStars: priceStars.ToString(CultureInfo.InvariantCulture)));

            Assert.AreEqual(TelegramStarsWorkerStatus.Paid, result.Status, result.Error);
            Assert.IsTrue(result.IsPaid);
            Assert.NotNull(result.PaidOrder);
            Assert.AreEqual(productId, result.PaidOrder.ProductId);
            Assert.AreEqual(amount, result.PaidOrder.GrantAmount);
            Assert.AreEqual(priceStars, result.PaidOrder.PriceStars);
            Assert.AreEqual("coins", result.PaidOrder.GrantType);
            Assert.AreEqual("XTR", result.PaidOrder.Currency);
        }

        [Test]
        public void ParsePendingResponse_ReturnsNotPaidWithoutReward()
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200, PaidJson(
                productId: null, grant: null, currency: null, priceStars: null, status: "\"pending\""));

            Assert.AreEqual(TelegramStarsWorkerStatus.NotPaid, result.Status, result.Error);
            Assert.IsFalse(result.IsPaid);
            Assert.IsTrue(result.HasValidStatusResponse);
            Assert.AreEqual(200, result.HttpStatusCode);
            Assert.AreEqual(OrderId, result.OrderId);
            Assert.AreEqual("pending", result.OrderStatus);
            Assert.IsNull(result.PaidOrder);
            Assert.IsNull(result.Error);
        }

        [TestCase("delivered")]
        [TestCase("pending")]
        public void ParseNonPaidStatus_ReturnsNotPaidWithoutReward(string status)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(status: "\"" + status + "\""));

            Assert.AreEqual(TelegramStarsWorkerStatus.NotPaid, result.Status, result.Error);
            Assert.IsFalse(result.IsPaid);
            Assert.AreEqual(status, result.OrderStatus);
            Assert.IsNull(result.PaidOrder);
        }

        [Test]
        public void ParsePendingResponseWithExtraGrantFields_StillDoesNotExposeReward()
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200, PaidJson(
                status: "\"pending\""));

            Assert.AreEqual(TelegramStarsWorkerStatus.NotPaid, result.Status, result.Error);
            Assert.IsNull(result.PaidOrder);
        }

        [TestCase(200, "{\"order\":{\"orderId\":\"" + OrderId + "\",\"status\":\"pending\"}}")]
        [TestCase(401, "{\"error\":\"Unauthorized\"}")]
        [TestCase(403, "{\"error\":\"Forbidden\"}")]
        [TestCase(404, "{\"error\":\"Not found\"}")]
        [TestCase(204, "")]
        [TestCase(400, "{\"error\":\"Bad request\"}")]
        [TestCase(409, "{\"error\":\"Conflict\"}")]
        [TestCase(429, "{\"error\":\"Too many requests\"}")]
        [TestCase(500, "{\"error\":\"Internal\"}")]
        [TestCase(502, "")]
        [TestCase(503, "{\"error\":\"Unavailable\"}")]
        [TestCase(599, "")]
        public void ParseHttp200_IsNeverAutomaticallyPaid(int httpStatusCode, string body)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, httpStatusCode, body);

            Assert.AreNotEqual(TelegramStarsWorkerStatus.Paid, result.Status);
            Assert.IsFalse(result.IsPaid);
            Assert.IsNull(result.PaidOrder);
        }

        [TestCase(0, TelegramStarsWorkerStatus.NetworkError)]
        [TestCase(-1, TelegramStarsWorkerStatus.NetworkError)]
        [TestCase(204, TelegramStarsWorkerStatus.InvalidResponse)]
        [TestCase(201, TelegramStarsWorkerStatus.InvalidResponse)]
        [TestCase(301, TelegramStarsWorkerStatus.UnexpectedError)]
        [TestCase(400, TelegramStarsWorkerStatus.UnexpectedError)]
        [TestCase(401, TelegramStarsWorkerStatus.Unauthorized)]
        [TestCase(403, TelegramStarsWorkerStatus.Forbidden)]
        [TestCase(404, TelegramStarsWorkerStatus.NotFound)]
        [TestCase(409, TelegramStarsWorkerStatus.UnexpectedError)]
        [TestCase(429, TelegramStarsWorkerStatus.UnexpectedError)]
        [TestCase(500, TelegramStarsWorkerStatus.ServerError)]
        [TestCase(502, TelegramStarsWorkerStatus.ServerError)]
        [TestCase(503, TelegramStarsWorkerStatus.ServerError)]
        [TestCase(599, TelegramStarsWorkerStatus.ServerError)]
        [TestCase(600, TelegramStarsWorkerStatus.UnexpectedError)]
        public void ParseHttpStatus_MapsToExpectedStatus(int httpStatusCode,
            TelegramStarsWorkerStatus expectedStatus)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, httpStatusCode, "{}");

            Assert.AreEqual(expectedStatus, result.Status);
            Assert.AreEqual(httpStatusCode > 0 ? httpStatusCode : 0, result.HttpStatusCode);
            Assert.AreEqual(OrderId, result.OrderId);
            Assert.IsNull(result.PaidOrder);
            Assert.IsFalse(string.IsNullOrEmpty(result.Error));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("not json")]
        [TestCase("null")]
        [TestCase("[]")]
        [TestCase("123")]
        [TestCase("{}")]
        [TestCase("{\"order\":null}")]
        [TestCase("{\"order\":{}}")]
        [TestCase("{\"order\":[]}")]
        [TestCase("{\"error\":\"Internal server error.\"}")]
        [TestCase("{\"orders\":[]}")]
        public void ParseInvalidBody_ReturnsInvalidResponse(string body)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200, body);

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsFalse(result.IsPaid);
            Assert.IsNull(result.PaidOrder);
            Assert.IsFalse(string.IsNullOrEmpty(result.Error));
        }

        [Test]
        public void ParseOverlyLargeBody_ReturnsInvalidResponse()
        {
            var body = new string(' ', 64 * 1024 + 1);

            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200, body);

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
        }

        [TestCase("\"other-order\"")]
        [TestCase("\"3F2B0C1E-5A7D-4E8C-9F10-123456789ABC\"")]
        [TestCase("\"\"")]
        [TestCase("null")]
        [TestCase(null)]
        public void ParseResponse_RejectsMissingOrMismatchedOrderId(string orderIdJson)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(orderId: orderIdJson));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
            Assert.IsFalse(result.IsPaid);
        }

        [TestCase(null)]
        [TestCase("null")]
        [TestCase("\"\"")]
        [TestCase("\"   \"")]
        [TestCase("\" paid \"")]
        [TestCase("\" pending \"")]
        [TestCase("\"cancelled\"")]
        [TestCase("\"unknown\"")]
        [TestCase("\"Paid\"")]
        [TestCase("\"PENDING\"")]
        [TestCase("\"DELIVERED\"")]
        public void ParseResponse_RejectsMissingOrInvalidStatus(string statusJson)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(status: statusJson));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
            Assert.IsFalse(result.IsPaid);
        }

        [TestCase(null)]
        [TestCase("null")]
        [TestCase("\"\"")]
        [TestCase("\"   \"")]
        [TestCase("\" coins_150\"")]
        [TestCase("\"coins_150 \"")]
        public void ParsePaidResponse_RejectsInvalidProductId(string productIdJson)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(productId: productIdJson));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
        }

        [Test]
        public void ParsePaidResponse_RejectsTooLongProductId()
        {
            var productId = new string('a', 129);

            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(productId: "\"" + productId + "\""));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
        }

        [TestCase("\"coins_150\"", "{\"type\":\"coins\",\"amount\":151}", "\"XTR\"", "1")]
        [TestCase("\"coins_150\"", "{\"type\":\"coins\",\"amount\":150}", "\"XTR\"", "2")]
        [TestCase("\"coins_150\"", "{\"type\":\"lives\",\"amount\":150}", "\"XTR\"", "1")]
        [TestCase("\"coins_unknown\"", "{\"type\":\"coins\",\"amount\":150}", "\"XTR\"", "1")]
        [TestCase("\"coins_150\"", "{\"type\":\"coins\",\"amount\":150}", "\"USD\"", "1")]
        public void ParsePaidResponse_RejectsWorkerCatalogMismatch(string productId, string grant, string currency,
            string priceStars)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(productId: productId, grant: grant, currency: currency, priceStars: priceStars));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
            Assert.IsFalse(result.IsPaid);
        }

        [TestCase(null)]
        [TestCase("null")]
        [TestCase("{}")]
        [TestCase("{\"type\":\"coins\"}")]
        [TestCase("{\"type\":\"\",\"amount\":150}")]
        [TestCase("{\"type\":\"lives\",\"amount\":150}")]
        [TestCase("{\"type\":\"COINS\",\"amount\":150}")]
        [TestCase("{\"type\":\"coins\",\"amount\":0}")]
        [TestCase("{\"type\":\"coins\",\"amount\":-5}")]
        public void ParsePaidResponse_RejectsInvalidGrant(string grantJson)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(grant: grantJson));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
        }

        [TestCase(null)]
        [TestCase("null")]
        [TestCase("\"\"")]
        [TestCase("\"USD\"")]
        [TestCase("\"xtr\"")]
        [TestCase("\"XTR \"")]
        public void ParsePaidResponse_RejectsInvalidCurrency(string currencyJson)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(currency: currencyJson));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
        }

        [TestCase(null)]
        [TestCase("null")]
        [TestCase("0")]
        [TestCase("-1")]
        public void ParsePaidResponse_RejectsInvalidPriceStars(string priceStarsJson)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(OrderId, 200,
                PaidJson(priceStars: priceStarsJson));

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidResponse, result.Status);
            Assert.IsNull(result.PaidOrder);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase(" order")]
        [TestCase("order ")]
        public void ParseResponse_InvalidRequestedOrderId_ReturnsInvalidOrderId(string requestedOrderId)
        {
            var result = TelegramStarsWorkerClient.ParsePaymentStatusResponse(requestedOrderId, 200,
                PaidJson());

            Assert.AreEqual(TelegramStarsWorkerStatus.InvalidOrderId, result.Status);
            Assert.IsNull(result.PaidOrder);
        }

        [Test]
        public void TryBuildPaymentStatusUri_EncodesOrderId()
        {
            const string specialOrderId = "order/id?x=1&y=2 +%#";

            Uri uri;
            string error;
            var built = TelegramStarsWorkerClient.TryBuildPaymentStatusUri(
                "https://worker.test/", specialOrderId, out uri, out error);

            Assert.IsTrue(built, error);
            Assert.IsNull(error);
            Assert.AreEqual("https", uri.Scheme);
            Assert.AreEqual("worker.test", uri.Host);
            Assert.AreEqual("/payment-status", uri.AbsolutePath);
            Assert.AreEqual("?order_id=order%2Fid%3Fx%3D1%26y%3D2%20%2B%25%23", uri.Query);
            Assert.AreEqual(
                "https://worker.test/payment-status?order_id=order%2Fid%3Fx%3D1%26y%3D2%20%2B%25%23",
                uri.AbsoluteUri);
        }

        [Test]
        public void TryBuildPaymentStatusUri_AllowsBasePathWithoutTrailingSlash()
        {
            Uri uri;
            string error;
            var built = TelegramStarsWorkerClient.TryBuildPaymentStatusUri(
                "https://worker.test/api/", OrderId, out uri, out error);

            Assert.IsTrue(built, error);
            Assert.AreEqual("https://worker.test/api/payment-status?order_id=" + OrderId, uri.AbsoluteUri);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("https://YOUR-WORKER-NAME.YOUR-SUBDOMAIN.workers.dev")]
        [TestCase("https://YOUR-WORKER-NAME.example.workers.dev")]
        [TestCase("https://worker.YOUR-SUBDOMAIN.workers.dev")]
        [TestCase("https://<worker>.workers.dev")]
        [TestCase("http://worker.test")]
        [TestCase("worker.test")]
        [TestCase("https://user:pass@worker.test")]
        [TestCase("https://worker.test?x=1")]
        [TestCase("https://worker.test#fragment")]
        public void TryBuildPaymentStatusUri_RejectsUnconfiguredOrInvalidBaseUrl(string baseUrl)
        {
            Uri uri;
            string error;
            var built = TelegramStarsWorkerClient.TryBuildPaymentStatusUri(baseUrl, OrderId, out uri, out error);

            Assert.IsFalse(built);
            Assert.IsNull(uri);
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase(" order")]
        [TestCase("order ")]
        public void TryBuildPaymentStatusUri_RejectsInvalidOrderId(string orderId)
        {
            Uri uri;
            string error;
            var built = TelegramStarsWorkerClient.TryBuildPaymentStatusUri("https://worker.test", orderId,
                out uri, out error);

            Assert.IsFalse(built);
            Assert.IsNull(uri);
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }

        [Test]
        public void DefaultConfiguration_UsesConfiguredWorkerUrl()
        {
            Assert.AreEqual("https://puzzle-match-telegram-stars.local-yany.workers.dev",
                TelegramStarsWorkerConfiguration.WorkerBaseUrl);
            Assert.IsTrue(TelegramStarsWorkerClient.IsConfigured);
        }

        [TestCase(null, "Worker base URL is not configured.")]
        [TestCase("", "Worker base URL is not configured.")]
        [TestCase("https://YOUR-WORKER-NAME.YOUR-SUBDOMAIN.workers.dev",
            "Worker base URL still contains a placeholder.")]
        public void RequestPaymentStatus_WhenNotConfigured_ReturnsNotConfiguredAndDoesNotRemainBusy(
            string workerBaseUrl, string expectedError)
        {
            var host = new GameObject("TelegramStarsWorkerClientTest");
            try
            {
                var client = host.AddComponent<TelegramStarsWorkerClient>();
                client.ConfigureWorker(new TelegramStarsWorkerClientConfiguration(workerBaseUrl));
                var results = new List<TelegramStarsWorkerResult>();

                var firstAccepted = client.RequestPaymentStatus(OrderId, results.Add);
                var secondAccepted = client.RequestPaymentStatus(OrderId, results.Add);

                Assert.IsFalse(firstAccepted);
                Assert.IsFalse(secondAccepted);
                Assert.IsFalse(client.IsBusy);
                Assert.AreEqual(2, results.Count);
                Assert.AreEqual(TelegramStarsWorkerStatus.NotConfigured, results[0].Status);
                Assert.AreEqual(TelegramStarsWorkerStatus.NotConfigured, results[1].Status);
                Assert.AreEqual(OrderId, results[0].OrderId);
                Assert.AreEqual(expectedError, results[0].Error);
                Assert.AreEqual(expectedError, results[1].Error);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase(" order")]
        [TestCase("order ")]
        public void RequestPaymentStatus_InvalidOrderId_ReturnsInvalidOrderId(string orderId)
        {
            var host = new GameObject("TelegramStarsWorkerClientTest");
            try
            {
                var client = host.AddComponent<TelegramStarsWorkerClient>();
                var results = new List<TelegramStarsWorkerResult>();

                var accepted = client.RequestPaymentStatus(orderId, results.Add);

                Assert.IsFalse(accepted);
                Assert.IsFalse(client.IsBusy);
                Assert.AreEqual(1, results.Count);
                Assert.AreEqual(TelegramStarsWorkerStatus.InvalidOrderId, results[0].Status);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void RequestPaymentStatus_NullCallback_Throws()
        {
            var host = new GameObject("TelegramStarsWorkerClientTest");
            try
            {
                var client = host.AddComponent<TelegramStarsWorkerClient>();

                Assert.Throws<ArgumentNullException>(() => client.RequestPaymentStatus(OrderId, null));
                Assert.IsFalse(client.IsBusy);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }
    }
}
