using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MvpLauncher.Infrastructure
{
    public sealed class DiscordLinkResult
    {
        public string Token { get; set; } = "";
        public string DiscordId { get; set; } = "";
        public string Username { get; set; } = "";
    }

    public sealed class DiscordApiException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public string? ErrorCode { get; }

        public DiscordApiException(HttpStatusCode statusCode, string? errorCode, string? message = null)
            : base(message ?? BuildMessage(statusCode, errorCode))
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
        }

        public bool IsUnauthorized => StatusCode == HttpStatusCode.Unauthorized;

        private static string BuildMessage(HttpStatusCode statusCode, string? errorCode)
        {
            if (statusCode == HttpStatusCode.Unauthorized)
                return "A munkamenet lejárt. Párosítsd újra a launchert.";

            return errorCode switch
            {
                "invalid_code" =>
                    "Érvénytelen kód. Ellenőrizd, hogy pontosan a bot által küldött kódot írtad-e be.",
                "expired" =>
                    "A kód lejárt. Kérj újat a botnál a !link paranccsal.",
                "used" =>
                    "Ezt a kódot már felhasználták. Kérj újat a botnál a !link paranccsal.",
                _ => $"A szerver hibát adott vissza (HTTP {(int)statusCode})."
            };
        }
    }

    public sealed class DiscordSyncService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public async Task<DiscordLinkResult> LinkAsync(
            string code,
            CancellationToken cancellationToken = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/auth/link"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = CreateJsonContent(new { code });

            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateApiExceptionAsync(response, cancellationToken).ConfigureAwait(false);

            var result = await ReadJsonAsync<DiscordLinkResult>(response, cancellationToken)
                .ConfigureAwait(false);

            if (result == null || string.IsNullOrWhiteSpace(result.Token))
                throw new InvalidOperationException("A szerver nem adott vissza érvényes tokent.");

            return result;
        }

        public async Task<AppSettings?> GetSettingsAsync(
            string token,
            CancellationToken cancellationToken = default)
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Get, "/api/settings", token);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateApiExceptionAsync(response, cancellationToken).ConfigureAwait(false);

            var json = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(json)) return null;

            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Null) return null;
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("A szerver érvénytelen beállításformátumot adott vissza.");

            var hasProperties = false;
            foreach (var _ in document.RootElement.EnumerateObject())
            {
                hasProperties = true;
                break;
            }

            // An empty object means there are no cloud settings yet. In that
            // case the caller keeps the local settings and uploads them.
            if (!hasProperties) return null;

            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            settings?.Normalize();
            return settings;
        }

        public async Task PutSettingsAsync(
            string token,
            AppSettings settings,
            CancellationToken cancellationToken = default)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            // Serialize on the caller's thread so later UI edits cannot mutate
            // the object while the request is being built.
            var json = JsonSerializer.Serialize(settings, JsonOptions);

            using var request = CreateAuthorizedRequest(HttpMethod.Put, "/api/settings", token);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateApiExceptionAsync(response, cancellationToken).ConfigureAwait(false);
        }

        public async Task UnlinkAsync(
            string token,
            CancellationToken cancellationToken = default)
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Post, "/api/auth/unlink", token);
            using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateApiExceptionAsync(response, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Megnézi, hogy a szinkron szerver (a bot) egyáltalán elérhető-e.
        /// Ez nem hitelesített hívás, ezért token nélkül is működik.
        /// </summary>
        public async Task<bool> IsServerReachableAsync(
            CancellationToken cancellationToken = default)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl("/health"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));

                using var response = await HttpClients.Shared
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Szerver elérhetőség ellenőrzés: {ex.Message}");
                return false;
            }
        }

        private static HttpRequestMessage CreateAuthorizedRequest(
            HttpMethod method,
            string path,
            string token)
        {
            var request = new HttpRequestMessage(method, BuildUrl(path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        private static StringContent CreateJsonContent(object value)
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            return new StringContent(json, Encoding.UTF8, "application/json");
        }

        private static async Task<T?> ReadJsonAsync<T>(
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(json)) return default;
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }

        private static async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(DiscordSyncConfig.RequestTimeout);

            try
            {
                return await HttpClients.Shared
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("A szinkron szerver nem válaszolt időben.");
            }
        }

        private static async Task<DiscordApiException> CreateApiExceptionAsync(
            HttpResponseMessage response,
            CancellationToken cancellationToken)
        {
            string? errorCode = null;

            try
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(json))
                {
                    using var document = JsonDocument.Parse(json);
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty("error", out var error) &&
                        error.ValueKind == JsonValueKind.String)
                    {
                        errorCode = error.GetString();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DiscordSync] Hibaüzenet olvasási hiba: {ex.Message}");
            }

            return new DiscordApiException(response.StatusCode, errorCode);
        }

        private static string BuildUrl(string path)
        {
            return DiscordSyncConfig.ApiBase.TrimEnd('/') + path;
        }
    }
}
