using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BoosterAI;

internal interface IIssueflowTokenStore
{
    string? Read();
    void Write(string token);
    void Delete();
}

internal enum IssueflowStatus { Empty, Checking, Valid, Invalid, Unavailable, StorageError }

/// <summary>Called on the UI thread. A token becomes available to panes only after GitHub and secure storage both succeed.</summary>
internal sealed class IssueflowCredentials(IIssueflowTokenStore store, HttpClient http)
{
    internal static IssueflowCredentials Current { get; } = new(new WindowsIssueflowStore(),
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 128 * 1024
        });

    internal string? ValidatedToken { get; private set; }
    internal bool IsValidated => ValidatedToken is not null;
    internal bool HasSavedToken { get; private set; }
    internal IssueflowStatus Status { get; private set; }
    internal event Action? Changed;
    internal event Action? StatusChanged;

    // Always check the saved credential again at startup. This also allows a retry after an offline start.
    internal Task InitializeAsync() => CheckAsync(null);

    internal async Task CheckAsync(string? candidate)
    {
        if (Status == IssueflowStatus.Checking) return;
        Status = IssueflowStatus.Checking;
        StatusChanged?.Invoke();
        try
        {
            var token = candidate?.Trim() ?? await Task.Run(store.Read);
            if (candidate is null) HasSavedToken = token is not null;
            if (token is null)
            {
                Status = IssueflowStatus.Empty;
                SetToken(null);
                return;
            }

            Status = await ValidateAsync(token);
            if (Status != IssueflowStatus.Valid)
            {
                // A failed replacement leaves the previously validated credential intact.
                if (candidate is null || token == ValidatedToken) SetToken(null);
                return;
            }
            if (candidate is not null) store.Write(token);
            HasSavedToken = true;
            SetToken(token);
        }
        catch (Win32Exception)
        {
            Status = IssueflowStatus.StorageError;
            if (candidate is null) SetToken(null);
        }
        finally { StatusChanged?.Invoke(); }
    }

    internal void Remove()
    {
        if (Status == IssueflowStatus.Checking) return;
        try
        {
            store.Delete();
            HasSavedToken = false;
            Status = IssueflowStatus.Empty;
            SetToken(null);
        }
        catch (Win32Exception)
        {
            Status = IssueflowStatus.StorageError;
        }
        StatusChanged?.Invoke();
    }

    private void SetToken(string? token)
    {
        if (token == ValidatedToken) return;
        ValidatedToken = token;
        Changed?.Invoke();
    }

    private async Task<IssueflowStatus> ValidateAsync(string token)
    {
        if (token.Length is 0 or > 1024 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            return IssueflowStatus.Invalid;

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/user");
        request.Headers.UserAgent.ParseAdd("BoosterAI");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return IssueflowStatus.Invalid;
            if (response.StatusCode != HttpStatusCode.OK) return IssueflowStatus.Unavailable;

            // A proxy sign-in page can also return 200. Never display response data or exception text.
            using var user = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            return user.RootElement.ValueKind == JsonValueKind.Object
                && user.RootElement.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(login.GetString()) ? IssueflowStatus.Valid : IssueflowStatus.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return IssueflowStatus.Unavailable;
        }
    }
}
