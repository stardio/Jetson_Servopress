using System.Net.Http.Json;
using System.Text.Json;

namespace LS_Ethercat.Services;

public sealed class JetsonApiClient
{
    private readonly HttpClient _httpClient;
    private string _baseUrl = "http://127.0.0.1:5000";

    public JetsonApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public string BaseUrl => _baseUrl;

    public void SetBaseUrl(string baseUrl)
    {
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? "http://127.0.0.1:5000"
            : baseUrl.Trim().TrimEnd('/');
    }

    public async Task<(bool ok, string message)> HealthAsync()
    {
        try
        {
            using var response = await _httpClient.GetAsync($"{_baseUrl}/api/health");
            string body = await response.Content.ReadAsStringAsync();
            return response.IsSuccessStatusCode
                ? (true, "Jetson backend reachable")
                : (false, $"Health check failed: {body}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<List<AdapterItem>> GetAdaptersAsync()
    {
        try
        {
            var adapters = await _httpClient.GetFromJsonAsync<List<AdapterItem>>($"{_baseUrl}/api/adapters");
            return adapters ?? new List<AdapterItem>();
        }
        catch
        {
            return new List<AdapterItem>();
        }
    }

    public Task<(bool ok, string message)> ConnectAsync(string adapterName)
        => PostAsync("/api/connect", new { adapterName });

    public Task<(bool ok, string message)> DisconnectAsync()
        => PostAsync("/api/disconnect", new { });

    public Task<(bool ok, string message)> ServoOnAsync(int axis)
        => PostAsync($"/api/axis/{axis}/servo-on", new { });

    public Task<(bool ok, string message)> ServoOffAsync(int axis)
        => PostAsync($"/api/axis/{axis}/servo-off", new { });

    public Task<(bool ok, string message)> FaultResetAsync(int axis)
        => PostAsync($"/api/axis/{axis}/fault-reset", new { });

    public Task<(bool ok, string message)> HomingAsync(int axis)
        => PostAsync($"/api/axis/{axis}/homing", new { });

    public Task<(bool ok, string message)> StopAsync(int axis)
        => PostAsync($"/api/axis/{axis}/stop", new { });

    public Task<(bool ok, string message)> MoveAsync(int axis, int targetPosition, int velocity, bool relative)
        => PostAsync($"/api/axis/{axis}/move", new { targetPosition, velocity, relative });

    public async Task<RemoteStatus?> GetStatusAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<RemoteStatus>($"{_baseUrl}/api/status");
        }
        catch
        {
            return null;
        }
    }

    public async Task<List<string>> GetLogsAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<List<string>>($"{_baseUrl}/api/logs") ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private async Task<(bool ok, string message)> PostAsync(string path, object payload)
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync($"{_baseUrl}{path}", payload);
            string body = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                return (true, string.IsNullOrWhiteSpace(body) ? "OK" : body);
            }

            return (false, string.IsNullOrWhiteSpace(body)
                ? $"HTTP {(int)response.StatusCode}"
                : body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}

public sealed record AdapterItem(int Index, string Name, string Description);

public sealed class RemoteStatus
{
    public bool IsConnected { get; set; }
    public int ActiveAxisCount { get; set; }
    public double SpeedOverride { get; set; }
    public List<RemoteAxisStatus> Axes { get; set; } = new();
}

public sealed class RemoteAxisStatus
{
    public int Axis { get; set; }
    public bool IsActive { get; set; }
    public ushort Statusword { get; set; }
    public int CurrentPosition { get; set; }
    public int TargetPosition { get; set; }
    public bool IsOperationEnabled { get; set; }
    public bool IsFault { get; set; }
    public ushort ErrorCode { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTime LastUpdate { get; set; }
    public int ActualVelocity { get; set; }
    public short ActualTorque { get; set; }
    public uint DigitalInput { get; set; }
    public uint DigitalOutput { get; set; }
}
