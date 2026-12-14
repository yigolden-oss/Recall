using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Microsoft.JSInterop;

using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed class RequestFailed(string code, string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class ApiClient(HttpClient http, Browser js) : IDisposable
{
    private string? _token;
    private DotNetObjectReference<ApiClient>? _listener;
    public bool CanManage => _token != null;
    public bool Remembered { get; private set; }
    public bool Offline { get; private set; }
    public event Action? Changed;

    public async Task ConnectAsync()
    {
        string? launch = await js.InvokeAsync<string?>("recall.takeLaunch");
        Access access = await SendAsync("access", ApiJson.Default.Access, bearer: launch ?? _token);
        _listener ??= DotNetObjectReference.Create(this);
        await js.InvokeVoidAsync("recall.bind", access.WorkspaceId, _listener);
        string? saved = await js.InvokeAsync<string?>("recall.read", "token");
        if (launch == null && _token == null && saved != null)
        {
            access = await SendAsync("access", ApiJson.Default.Access, bearer: saved);
        }
        _token = access.Mode == "manage" ? launch ?? _token ?? saved : null;
        Remembered = saved != null && await RememberAsync(_token != null) && _token != null;
        // Only reconnect resumes operation observation. An unrelated successful read
        // must not remove the reconnect control while a write has an unknown outcome.
        Offline = false;
        Changed?.Invoke();
    }

    public async Task<bool> RememberAsync(bool enabled)
    {
        bool success = await js.InvokeAsync<bool>("recall.save", "token", enabled ? _token : null);
        if (success)
        {
            Remembered = enabled;
        }
        Changed?.Invoke();
        return success;
    }

    [JSInvokable]
    public void Forget()
    {
        _token = null;
        Remembered = false;
        Changed?.Invoke();
    }

    public async Task SignOutAsync()
    {
        Forget();
        await js.InvokeVoidAsync("recall.forget");
    }

    public Task<T> Get<T>(string path, JsonTypeInfo<T> result, CancellationToken cancellation = default)
        => SendAsync(path, result, cancellation: cancellation);

    private static HttpRequestMessage Local(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, "api/" + path);
        request.SetBrowserRequestMode(BrowserRequestMode.SameOrigin);
        request.SetBrowserRequestOption("redirect", "error");
        return request;
    }

    public async IAsyncEnumerable<OperationView> WatchOperationAsync(string id,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        using HttpRequestMessage request = Local(HttpMethod.Get, $"operations/{Uri.EscapeDataString(id)}/events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var silence = TimeSpan.FromSeconds(25);
        timeout.CancelAfter(silence);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Operation stream unavailable.");
        }
        await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        await foreach (SseItem<string> item in SseParser.Create(stream).EnumerateAsync(timeout.Token))
        {
            if (item.EventType != "operation" ||
                JsonSerializer.Deserialize(item.Data, ApiJson.Default.OperationView) is not { } view || !Valid(view, id))
            {
                throw new InvalidDataException("Unexpected operation event.");
            }
            timeout.CancelAfter(silence);
            yield return view;
        }
    }

    internal static bool Valid(OperationView view, string id) => view.Id == id && view.StatusUrl == "/api/operations/" + id &&
        !string.IsNullOrWhiteSpace(view.Phase) && view.Target != null && view.ElapsedMs >= 0 &&
        view.Processed is not < 0 && view.Total is not < 0 && view.Status is "running" or "completed" or "failed" &&
        (view.Status == "failed") == (view.Error != null);

    public Task<T> Post<T, TBody>(string path, TBody body, JsonTypeInfo<TBody> input, JsonTypeInfo<T> result)
        => SendAsync(path, result, HttpMethod.Post, JsonContent.Create(body, input));

    public Task<T> Write<T>(string path, JsonTypeInfo<T> result, HttpContent? content = null, bool delete = false)
        => SendAsync(path, result, delete ? HttpMethod.Delete : HttpMethod.Post, content,
            _token ?? throw new RequestFailed("unauthorized", "Reopen the launch link to manage this workspace."));

    private async Task<T> SendAsync<T>(string path, JsonTypeInfo<T> result, HttpMethod? method = null, HttpContent? content = null, string? bearer = null,
        CancellationToken cancellation = default)
    {
        using HttpRequestMessage request = Local(method ?? HttpMethod.Get, path);
        request.Content = content;
        // Firefox sends Origin: null for same-origin POSTs under the entry page's
        // no-referrer policy. Send just the origin on writes and read-only POSTs.
        if (request.Method != HttpMethod.Get)
        {
            request.SetBrowserRequestOption("referrerPolicy", "origin");
        }
        if (bearer is { Length: 43 } && bearer.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        try
        {
            using HttpResponseMessage response = await http.SendAsync(request, cancellation);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await SignOutAsync();
            }
            if (!response.IsSuccessStatusCode)
            {
                ApiError? error;
                try
                {
                    error = await response.Content.ReadFromJsonAsync(ApiJson.Default.ApiError, cancellation);
                }
                catch (JsonException)
                {
                    throw new RequestFailed("response", "Unexpected server response. Reload the workspace.", response.StatusCode);
                }
                throw new RequestFailed(error?.Code ?? "request_failed", error?.Message ?? "Request failed.", response.StatusCode);
            }
            return await response.Content.ReadFromJsonAsync(result, cancellation) ?? throw new JsonException();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            Offline = true;
            Changed?.Invoke();
            throw new RequestFailed("offline", "Server unavailable. Check that recall serve is still running.");
        }
        catch (JsonException)
        {
            throw new RequestFailed("response", "Unexpected server response. Reload the workspace.");
        }
    }

    public void Dispose() => _listener?.Dispose();
}
