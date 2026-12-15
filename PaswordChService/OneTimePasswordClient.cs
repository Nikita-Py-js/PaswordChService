using System;
using System.Net.Http;
using System.Text;

namespace PaswordChService
{
    /// <summary>
    /// Клиент API ссылок с ограниченным числом просмотров (IIS-сервис на /Api.ashx).
    /// Синхронный — рассчитан на вызовы из фоновых задач службы.
    /// Не использует внешних JSON-библиотек, парсит только нужные поля.
    /// </summary>
    public sealed class OneTimePasswordClient : IDisposable
    {
        private readonly HttpClient _http;
        internal const int TimeoutSeconds = 30;
        internal sealed class ApiException : Exception
        {
            internal ApiException(string message) : base(message) { }
        }

        public OneTimePasswordClient(string baseUrl, string apiKey, bool ignoreSslErrors = false)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ArgumentException("baseUrl не задан", nameof(baseUrl));
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("apiKey не задан", nameof(apiKey));

            var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };

            if (ignoreSslErrors)
            {
                handler.ServerCertificateCustomValidationCallback =
                    (msg, cert, chain, errors) => true;
            }

            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(TimeoutSeconds)
            };
            _http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        }

        /// <summary>
        /// Создаёт ссылку. Бросает Exception при любой ошибке HTTP/парсинга.
        /// </summary>
        public OneTimePasswordResult CreateLink(string secret, int ttlMinutes, int? maxViews = null)
        {
            var request = new System.Collections.Generic.Dictionary<string, object>
            {
                { "secret", secret }, { "ttl", ttlMinutes }
            };
            if (maxViews.HasValue) request["maxViews"] = Math.Max(1, maxViews.Value);
            var payload = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(request);

            using (var content = new StringContent(payload, Encoding.UTF8, "application/json"))
            using (var resp = _http.PostAsync("Api.ashx", content).GetAwaiter().GetResult())
            {
                if (!resp.IsSuccessStatusCode)
                    throw new ApiException($"API HTTP {(int)resp.StatusCode}");

                if (resp.Content == null) throw new ApiException("Пустой ответ API");
                var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var result = new System.Web.Script.Serialization.JavaScriptSerializer()
                    .Deserialize<OneTimePasswordResult>(body);
                if (result == null || string.IsNullOrEmpty(result.Url))
                    throw new ApiException("Ответ API не содержит url");
                if (result.ExpiresMinutes < 1) result.ExpiresMinutes = ttlMinutes;
                // Старый API выдавал только одноразовые ссылки.
                if (result.MaxViews < 1) result.MaxViews = 1;
                return result;
            }
        }

        public void Dispose() => _http.Dispose();
    }

    public sealed class OneTimePasswordResult
    {
        public string Url { get; set; }
        public string Id { get; set; }
        public int MaxViews { get; set; }
        public int ExpiresMinutes { get; set; }
        public string ExpiresAtUtc { get; set; }
    }
}
