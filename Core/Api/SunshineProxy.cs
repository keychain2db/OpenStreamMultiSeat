using OpenStreamMS.Services.Sunshine;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace OpenStreamMS.Core.Api;

/// <summary>Authenticated, certificate-pinned loopback management of Apollo instances.</summary>
public sealed class SunshineProxy(StreamSessionService sessions)
{
    // Apollo has a single server-side cookie. Serialize login + request per instance.
    private static readonly ConditionalWeakTable<StreamSession, SemaphoreSlim> Gates = new();
    // The pinned instance is still a process running under an ordinary user.
    private const long MaximumResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    public async Task<(int StatusCode, JsonElement? Body)> SendJsonAsync(
        StreamSession session, HttpMethod method, string path, object? body = null,
        CancellationToken ct = default)
    {
        var gate = Gates.GetValue(session, _ => new SemaphoreSlim(1, 1));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestBudget);
        bool entered = false;
        try
        {
            await gate.WaitAsync(deadline.Token);
            entered = true;
            if (string.IsNullOrEmpty(session.SunshineAuthUser) ||
                string.IsNullOrEmpty(session.SunshineAuthPass) ||
                sessions.GetSunshineCertificatePin(session.Id) is not { } pin)
                return (503, null);

            using var handler = SunshineTlsIdentity.CreateHandler(pin, session.SunshineWebPort);
            handler.UseCookies = true;
            handler.CookieContainer = new CookieContainer();
            using var http = new HttpClient(handler)
            {
                Timeout = RequestBudget,
                MaxResponseContentBufferSize = MaximumResponseBytes,
            };
            var origin = new Uri($"https://127.0.0.1:{session.SunshineWebPort}/");
            if (!path.StartsWith("/api/", StringComparison.Ordinal) ||
                !Uri.TryCreate(origin, path, out var target) || target.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority) ||
                !target.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                throw new ArgumentException("Invalid Apollo API path.", nameof(path));
            using var login = await http.PostAsync(new Uri(origin, "api/login"),
                JsonContent(new { username = session.SunshineAuthUser, password = session.SunshineAuthPass }), deadline.Token);
            if (!login.IsSuccessStatusCode) return ((int)login.StatusCode, null);
            if (handler.CookieContainer.GetCookies(origin)["auth"] is not { Secure: true, Value.Length: > 0 })
                return (503, null);

            using var req = new HttpRequestMessage(method, target);
            if (body is not null || method == HttpMethod.Post) req.Content = JsonContent(body ?? new { });
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, deadline.Token);
            var text = await resp.Content.ReadAsStringAsync(deadline.Token);
            JsonElement? parsed = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        parsed = doc.RootElement.Clone();
                }
                catch (JsonException) { }
            }
            // These management endpoints return JSON objects. Do not let a
            // malformed success response become an exception or empty success.
            if (resp.IsSuccessStatusCode && parsed is null) return (502, null);
            return ((int)resp.StatusCode, parsed);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
            (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (503, null);
        }
        finally { if (entered) gate.Release(); }
    }

    private static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
