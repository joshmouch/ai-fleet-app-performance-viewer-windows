using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PerformanceViewer.Components;

namespace PerformanceViewer.Web;

public sealed class ClickHouseFileHistory : IFileHistory
{
    public sealed class Source
    {
        public string Name { get; set; } = "";
        /// <summary>"file-window": this viewer's archived windows; "execution": AI Fleet's execution tree, whose Host is the place
        /// (for example "win-cluster-1/windows") and whose rows are processes (ExecutionProcessWindow).</summary>
        public string Kind { get; set; } = "file-window";
        public string Host { get; set; } = "";
        public string Scope { get; set; } = "host";
        public string Layer { get; set; } = "physical";
        public int LookbackHours { get; set; } = 24;
        public Uri? Endpoint { get; set; }
        public string? User { get; set; }
        public string? PasswordEnvironment { get; set; }
    }

    private readonly Dictionary<string, Source> sources;
    private readonly IHttpClientFactory clients;
    public ClickHouseFileHistory(IConfiguration config, IHttpClientFactory clients)
    {
        this.clients = clients;
        sources = (config.GetSection("FileHistory").Get<Source[]>() ?? []).ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var s in sources.Values)
            if (string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Host) || s.LookbackHours < 1 || s.Kind is not ("file-window" or "execution") ||
                string.IsNullOrEmpty(s.Scope) || s.Layer is not ("physical" or "guest-logical") ||
                s.Endpoint is not { IsAbsoluteUri: true } url || url.Scheme is not ("http" or "https") ||
                url.Query.Length != 0 || url.Fragment.Length != 0 || url.UserInfo.Length != 0)
                throw new InvalidDataException("Invalid FileHistory source configuration.");
    }

    public Task<string[]> SourcesAsync(CancellationToken stop) => Task.FromResult(sources.Keys.ToArray());

    public async Task<StoredFileWindow?> ReadAsync(string source, DateTimeOffset at, CancellationToken stop)
    {
        if (!sources.TryGetValue(source, out var s)) throw new KeyNotFoundException("Unknown history source.");
        static string Bound(DateTimeOffset t) => Uri.EscapeDataString(t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        var from = at.AddHours(-s.LookbackHours);
        var url = new UriBuilder(s.Endpoint!) { Query = $"readonly=1&session_timezone=UTC&log_comment={ExecutionProcessWindow.LogComment}" +
            $"&output_format_json_quote_64bit_integers=0&param_host={Uri.EscapeDataString(s.Host)}" +
            $"&param_scope={Uri.EscapeDataString(s.Scope)}&param_layer={Uri.EscapeDataString(s.Layer)}" +
            $"&param_from={Bound(from)}&param_to={Bound(at.AddMilliseconds(1))}" };
        if (s.Kind == "execution") return await ReadExecutionAsync(s, url.Uri, stop);
        const string sql = """
            SELECT Variants = 1 AS UniqueBody, if(Variants = 1, Body, '') AS Body
            FROM otel.performance_file_window_latest(host={host:String}, scope={scope:String}, layer={layer:String},
                from={from:DateTime64(3)}, to={to:DateTime64(3)})
            FORMAT JSONEachRow
            """;
        using var response = await QueryAsync(s, url.Uri, sql, stop);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop));
        var line = await reader.ReadLineAsync(stop);
        if (string.IsNullOrEmpty(line)) return null;
        using var record = JsonDocument.Parse(line);
        if (record.RootElement.GetProperty("UniqueBody").GetInt32() != 1)
            throw new InvalidDataException("Stored copies of this window disagree.");
        var window = StoredFileWindow.Decode(record.RootElement.GetProperty("Body").GetString()!);
        if (window.Host != s.Host || window.Scope != s.Scope || window.Layer != s.Layer)
            throw new InvalidDataException("Stored window does not match the configured source.");
        return window;
    }

    /// <summary>The newest minute of the place's process rows ending at or before the requested time, within the lookback. A byte
    /// counter is summed only where it was measured: absent cells read NULL and a gap-affected series writes -1, so both are skipped.</summary>
    private async Task<StoredFileWindow?> ReadExecutionAsync(Source s, Uri url, CancellationToken stop)
    {
        const string sql = $$"""
            WITH (SELECT max(toStartOfMinute(ended_at)) FROM {{ExecutionProcessWindow.Table}}
                  WHERE place = {host:String} AND level = 'process' AND ended_at > {from:DateTime64(3)} AND ended_at <= {to:DateTime64(3)}
                    AND (usage['storageReadBytes.total'] >= 0 OR usage['storageWriteBytes.total'] >= 0)) AS minute
            SELECT toUInt32OrZero(extract(bounded_process_run_id, '/([0-9]+)@')) AS pid, any(action) AS process,
              toInt64(sum(if(usage['storageReadBytes.total'] >= 0, usage['storageReadBytes.total'], 0))) AS readBytes,
              toInt64(sum(if(usage['storageWriteBytes.total'] >= 0, usage['storageWriteBytes.total'], 0))) AS writeBytes,
              toString(min(started_at)) AS start, toString(max(ended_at)) AS end
            FROM {{ExecutionProcessWindow.Table}}
            WHERE place = {host:String} AND level = 'process' AND toStartOfMinute(ended_at) = minute
            GROUP BY pid
            FORMAT JSONEachRow
            """;
        using var response = await QueryAsync(s, url, sql, stop);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop));
        var rows = new List<ExecutionProcessRow>();
        DateTimeOffset? start = null, end = null;
        static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        for (var line = await reader.ReadLineAsync(stop); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync(stop))
        {
            using var row = JsonDocument.Parse(line);
            var r = row.RootElement;
            rows.Add(new ExecutionProcessRow(r.GetProperty("pid").GetInt32(), r.GetProperty("process").GetString() ?? "",
                r.GetProperty("readBytes").GetInt64(), r.GetProperty("writeBytes").GetInt64()));
            var rowStart = Utc(r.GetProperty("start").GetString()!); var rowEnd = Utc(r.GetProperty("end").GetString()!);
            if (start is null || rowStart < start) start = rowStart;
            if (end is null || rowEnd > end) end = rowEnd;
        }
        return start is { } first && end is { } last ? ExecutionProcessWindow.From(s.Host, first, last, rows) : null;
    }

    private async Task<HttpResponseMessage> QueryAsync(Source s, Uri url, string sql, CancellationToken stop)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(sql, Encoding.UTF8, "text/plain") };
        if (!string.IsNullOrEmpty(s.User))
        {
            var password = s.PasswordEnvironment == null ? "" : Environment.GetEnvironmentVariable(s.PasswordEnvironment)
                ?? throw new InvalidDataException("History source credential is unavailable.");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(s.User + ":" + password)));
        }
        var client = clients.CreateClient("file-history");
        var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stop);
        response.EnsureSuccessStatusCode();
        return response;
    }
}
