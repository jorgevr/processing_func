using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DatasetProcessingFunction.IntegrationTests.Telemetry;

/// <summary>
/// A local stand-in for the Application Insights ingestion endpoint. It accepts every POST, records the
/// (decompressed) body and answers with a success payload, so a test can see what the real Azure Monitor exporter sends.
/// </summary>
internal sealed class LocalIngestionEndpoint : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly List<string> _bodies = [];
    private readonly Task _loop;

    public LocalIngestionEndpoint()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Endpoint = $"http://localhost:{port}/";
        _listener.Prefixes.Add(Endpoint);
        _listener.Start();
        _loop = Task.Run(Loop);
    }

    public string Endpoint { get; }

    public string ConnectionString =>
        $"InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint={Endpoint}";

    public IReadOnlyList<string> Bodies
    {
        get { lock (_gate) return _bodies.ToArray(); }
    }

    public async Task<bool> WaitForAsync(Func<string, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Bodies.Any(predicate)) return true;
            await Task.Delay(50);
        }
        return Bodies.Any(predicate);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { return; }

            try
            {
                using var raw = ctx.Request.InputStream;
                using var buffer = new MemoryStream();
                await raw.CopyToAsync(buffer);
                buffer.Position = 0;

                Stream body = buffer;
                if (string.Equals(ctx.Request.Headers["Content-Encoding"], "gzip", StringComparison.OrdinalIgnoreCase))
                    body = new GZipStream(buffer, CompressionMode.Decompress);

                using var reader = new StreamReader(body, Encoding.UTF8);
                var text = await reader.ReadToEndAsync();
                lock (_gate) _bodies.Add(text);

                var count = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                var reply = Encoding.UTF8.GetBytes(
                    $"{{\"itemsReceived\":{count},\"itemsAccepted\":{count},\"errors\":[]}}");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(reply);
            }
            catch
            {
                // A test endpoint: a malformed request must not stop the loop.
            }
            finally
            {
                ctx.Response.Close();
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* listener closed */ }
        _cts.Dispose();
    }
}
