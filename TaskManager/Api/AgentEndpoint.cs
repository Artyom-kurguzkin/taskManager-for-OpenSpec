using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TaskManager.Mcp;

namespace TaskManager.Api;

/// <summary>Where the endpoint listens and how it is guarded. <see cref="AfterWrite"/>: called after a tool call that wrote (the app passes <c>Workspace.Notify</c>).</summary>
public sealed record AgentEndpointOptions(int Port, string Home, string Token, string Version)
{
    public Action? AfterWrite { get; init; }

    /// <summary>Awaited before a tool call is handled (the app passes a wait for the repository load, so a call that arrives while the app is starting answers from the loaded board, not an empty one).</summary>
    public Func<Task>? BeforeCall { get; init; }

    /// <summary>Decision 3 (#wi254): a second start of the app asks the running one to come to the front (POST /activate, with the token) and exits; the app passes its main window's activation.</summary>
    public Action? Activate { get; init; }
}

/// <summary>What Settings shows: serving on a port, or not, and why (another window of the app holds the port, or the problem).</summary>
public sealed record AgentEndpointStatus(bool Running, int Port, bool ServedByAnotherWindow, string? Problem = null);

/// <summary>The endpoint's status now (the host registers it; Settings reads it).</summary>
public delegate AgentEndpointStatus AgentStatus();

/// <summary>
/// The app's one door for agents, inside the app's own process: stateless Streamable HTTP MCP on 127.0.0.1 only (local access, no token to manage), Origin validated, and only /activate guarded by the app's own file token,
/// and server.json (pid, port, version) in the app's folder so a second copy of the app can tell the port is held. Agents connect straight here; there is no second process to start, replace or stop, and nothing here can ask the app to exit.
/// A second copy of the app finds the port taken: it serves nothing, leaves server.json alone and says another window serves agents.
/// </summary>
public sealed class AgentEndpoint : IAsyncDisposable
{
    private readonly WebApplication? app;
    private readonly string? serverJson;
    private readonly string? written;

    private AgentEndpoint(AgentEndpointStatus status, WebApplication? app = null, string? serverJson = null, string? written = null)
    {
        Status = status;
        this.app = app;
        this.serverJson = serverJson;
        this.written = written;
    }

    public AgentEndpointStatus Status { get; }
    public int Port => Status.Port;

    /// <summary>Starts listening, or reports why it does not; it never throws for a port that is taken or a folder that cannot be written.</summary>
    public static async Task<AgentEndpoint> StartAsync(AgentEndpointOptions options)
    {
        byte[] token = Encoding.UTF8.GetBytes(options.Token);
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port}");   // loopback only
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new SharedLogProvider());   // the endpoint's lines land in the run's log, next to the app's
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.Services.Configure<ConsoleLifetimeOptions>(o => o.SuppressStatusMessages = true);
        builder.Services.AddMcpServer()
            .WithHttpTransport(o => o.Stateless = true)
            .AddBoardTools(new BoardHost(options.AfterWrite, DefaultToWorkingDirectory: false));   // the app serves every repository: each call names its own `repo`

        WebApplication app = builder.Build();
        // Kestrel does not flow the starter's AsyncLocals into a request. A request runs in the context that started the endpoint instead: the app's own is empty, and a test's carries its own module state.
        ExecutionContext? starter = ExecutionContext.Capture();
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.Origin.Count > 0 && !IsLocalOrigin(ctx.Request.Headers.Origin[0]!))
            {   // the spec: a local server MUST validate Origin (DNS rebinding)
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            bool activate = ctx.Request.Path == "/activate";
            if (activate && !HasToken(ctx.Request.Headers.Authorization.ToString(), token))
            {   // only /activate is guarded, by the app's own file token: it proves a caller is a second copy of the app, not a stray local process bringing the window up. The board itself is open on loopback (local access only, no token to manage).
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                ctx.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }
            bool health = HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path == "/health";
            if (!health && !activate && options.BeforeCall is { } before) await before();   // an activation does not wait for the repository load
            // an optional hint of where the caller works (percent-encoded: a header is ASCII). Its name is not taken from here: every write names its agent (#wi217)
            string? caller = Header(ctx, "X-Rtm-Repo");
            Task rest = Task.CompletedTask;
            void Enter() { BoardMcp.CallerRepo.Value = caller; rest = next(); }   // the rest of the pipeline starts in the starter's context and keeps it across its awaits
            if (starter is null) Enter(); else ExecutionContext.Run(starter, _ => Enter(), null);
            await rest;
        });
        app.MapGet("/health", () => Results.Json(new { ok = true, pid = Environment.ProcessId, version = options.Version }));
        app.MapMcp("/mcp");
        app.MapPost("/activate", () => { options.Activate?.Invoke(); return Results.Ok(new { ok = options.Activate is not null }); });   // the one route behind the token (the others are open on loopback)

        try { await app.StartAsync(); }
        catch (Exception e)
        {   // typically: another window of the app already holds the port
            bool other = HeldByAnotherWindow(options.Home, options.Port);   // decided from files and the process table, never from a probe that can time out under load
            app.Logger.LogWarning(e, "could not listen on 127.0.0.1:{Port}", options.Port);
            try { await app.DisposeAsync(); } catch (Exception) { /* never started */ }
            return new AgentEndpoint(new AgentEndpointStatus(false, options.Port, other, other ? null : e.Message));
        }

        int actual = new Uri(app.Urls.First()).Port;   // differs from the asked port for port 0
        string file = Path.Combine(options.Home, "server.json");
        string json = JsonSerializer.Serialize(new { pid = Environment.ProcessId, port = actual, version = options.Version, started = DateTime.UtcNow });
        try
        {
            Directory.CreateDirectory(options.Home);
            File.WriteAllText(file, json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {   // serving without being found is no use, but the window must still open
            app.Logger.LogError(e, "could not write {File}", file);
            return new AgentEndpoint(new AgentEndpointStatus(true, actual, false, "server.json could not be written; agents cannot find the app"), app);
        }
        app.Logger.LogInformation("serving MCP on http://127.0.0.1:{Port}/mcp (pid {Pid})", actual, Environment.ProcessId);
        return new AgentEndpoint(new AgentEndpointStatus(true, actual, false), app, file, json);
    }

    public async ValueTask DisposeAsync()
    {
        if (app is null) return;
        try
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(3));
            await app.StopAsync(limit.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
        await app.DisposeAsync();
        try { if (serverJson is not null && File.Exists(serverJson) && File.ReadAllText(serverJson) == written) File.Delete(serverJson); }   // not a successor's file
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The port is taken by another window of the app when this home's server.json (written by the one that serves, before its start returned) names that port and a live process.
    /// Whatever the bind failure looked like, this answer does not change.
    /// </summary>
    internal static bool HeldByAnotherWindow(string home, int port)
    {
        try
        {   // read here, not through the host's Paths: the folder is the options' home, and this file does not move with the host's folders
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "server.json")));
            if (d.RootElement.GetProperty("port").GetInt32() != port) return false;
            using System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById(d.RootElement.GetProperty("pid").GetInt32());
            return !p.HasExited;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or System.ComponentModel.Win32Exception)
        {   // no file, an unreadable one, or no such process: nobody else is known to serve
            return false;
        }
    }

    private static bool IsLocalOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttp && u.Host is "127.0.0.1" or "localhost";

    private static bool HasToken(string header, byte[] token) =>
        header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[7..].Trim()), token);

    private static string? Header(HttpContext ctx, string name) => ctx.Request.Headers[name].ToString() is { Length: > 0 } v ? Uri.UnescapeDataString(v) : null;
}

/// <summary>Hands the host's loggers over to the app's one factory (<see cref="TaskManager.Helpers.AppLog"/>), so the endpoint has no sink of its own.</summary>
internal sealed class SharedLogProvider : ILoggerProvider
{
    public ILogger CreateLogger(string category) => TaskManager.Helpers.AppLog.Logger(category);
    public void Dispose() { }
}
