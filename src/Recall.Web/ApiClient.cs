using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Microsoft.JSInterop;

using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed class RequestFailed(string code, string message) : Exception(message)
{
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
        // Only reconnect resumes operation polling. An unrelated successful read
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

    public Task<T> Get<T>(string path, JsonTypeInfo<T> result) => SendAsync(path, result);

    public Task<T> Post<T, TBody>(string path, TBody body, JsonTypeInfo<TBody> input, JsonTypeInfo<T> result)
        => SendAsync(path, result, HttpMethod.Post, JsonContent.Create(body, input));

    public Task<T> Write<T>(string path, JsonTypeInfo<T> result, HttpContent? content = null, bool delete = false)
        => SendAsync(path, result, delete ? HttpMethod.Delete : HttpMethod.Post, content,
            _token ?? throw new RequestFailed("unauthorized", "Reopen the launch link to manage this workspace."));

    private async Task<T> SendAsync<T>(string path, JsonTypeInfo<T> result, HttpMethod? method = null, HttpContent? content = null, string? bearer = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, "api/" + path) { Content = content };
        request.SetBrowserRequestMode(BrowserRequestMode.SameOrigin);
        request.SetBrowserRequestOption("redirect", "error");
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
            using HttpResponseMessage response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await SignOutAsync();
            }
            if (!response.IsSuccessStatusCode)
            {
                ApiError? error = await response.Content.ReadFromJsonAsync(ApiJson.Default.ApiError);
                throw new RequestFailed(error?.Code ?? "request_failed", error?.Message ?? "Request failed.");
            }
            return await response.Content.ReadFromJsonAsync(result) ?? throw new JsonException();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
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
