using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Dnf90.Launcher.Diagnostics;
using ServerS5A3;

internal static class DiagnosticContextChecks
{
    internal static ContextSnapshot Snapshot(string correlation, string instance, ulong generation, string? character, string status = "current")
    {
        var fields = DiagnosticContext.Keys.ToDictionary(k => k, _ => new ContextValue(null, "unavailable", "not_in_scene"));
        foreach (var key in new[] { "character_id", "character_name", "character_generation" }) fields[key] = character is null ? new(null, "unavailable", "not_selected") : new(key == "character_name" ? character : "17", "current", "");
        fields["connection_id"] = new("game-000001", "current", "");
        fields["settlement_phase"] = new("cards_revealed", "current", "");
        return new(correlation, instance, generation, DateTimeOffset.UtcNow.ToString("O"), "authenticated_game_session", status, fields);
    }
    internal static async Task Run(string temp, Action<bool, string> check)
    {
        var id = Guid.NewGuid().ToString("N"); var instance = Guid.NewGuid().ToString("N");
        using var feed = new DiagnosticContextFeed(id);
        var utc = DateTimeOffset.UtcNow;
        ContextReply Reply(ulong seq, ContextSnapshot snapshot, params ContextEvent[] events) => new(1, id, utc.ToString("O"), utc.ToString("O"), seq, false, snapshot, events);
        var a = Snapshot(id, instance, 1, "示例角色甲");
        await CheckNegotiation(Reply(1, a), check);
        var b = Snapshot(id, instance, 1, "示例角色乙");
        feed.Apply(Reply(1, a, new ContextEvent(1, "character_changed", a)), utc.AddMilliseconds(-20), utc.AddMilliseconds(20), 40);
        check(feed.Snapshot().Fields["character_name"].Value == "示例角色甲", "authenticated current character collected");
        var selection = Snapshot(id, instance, 1, null);
        feed.Apply(Reply(2, selection, new ContextEvent(2, "character_changed", selection)), utc, utc, 0);
        check(feed.Snapshot().Fields["character_name"].Value is null, "return to selection clears previous character");
        feed.Apply(Reply(3, b, new ContextEvent(3, "character_changed", b)), utc, utc, 0);
        var reconnect = b with { Connection_generation = 2 };
        feed.Apply(Reply(4, reconnect, new ContextEvent(4, "connection_changed", reconnect)), utc, utc, 0);
        bool Reject(ContextReply value) { try { feed.Apply(value, utc, utc, 0); return false; } catch (InvalidDataException) { return true; } }
        check(Reject(Reply(5, a, new ContextEvent(5, "context_changed", a))), "retired connection cannot replace character B after reconnect");
        check(feed.Snapshot().Fields["character_name"].Value == "示例角色乙", "failed response leaves prior validated context intact");
        check(Reject(Reply(5, b with { Correlation_id = Guid.NewGuid().ToString("N") })), "another client correlation is rejected");
        var oldCharacter = new Dictionary<string, ContextValue>(reconnect.Fields) { ["character_generation"] = new("1", "current", "") };
        check(Reject(Reply(5, reconnect with { Fields = oldCharacter })), "retired character generation cannot override current identity within a connection");
        var malformed = new Dictionary<string, ContextValue>(b.Fields) { ["token"] = new("SECRET", "current", "") };
        check(Reject(Reply(5, b with { Fields = malformed })), "undeclared fields cannot enter private log");
        foreach (var count in new[] { 15, 18, 25, 64 }) {
            using var compatible = new DiagnosticContextFeed(id);
            var extended = new Dictionary<string, ContextValue>(a.Fields);
            for (var i = 15; i < count; i++) extended["future_" + i] = new("bearer-DO-NOT-PERSIST", "current", "");
            var changes = compatible.Apply(Reply(1, a with { Fields = extended }, new ContextEvent(1, "future_event", a with { Fields = extended })), utc, utc, 0);
            check(compatible.Snapshot().Fields.Count == 15 && compatible.Snapshot().UnknownFieldCount == count - 15,
                $"{count}-field wire accepted and unknown values removed before retention");
            check(changes.Single().Kind == "server_context_event" && changes.Single().Context.EventKind == "future_event", "unknown event kind retains bounded identity");
        }
        foreach (var key in new[] { "token", "ticket", "sessionticket", "command_line", "account", "chat", "secret", "api_key" }) {
            using var rejected = new DiagnosticContextFeed(id);
            try {
                rejected.Apply(Reply(1, a with { Fields = new(a.Fields) { [key] = new("DO-NOT-PERSIST", "current", "") } }), utc, utc, 0);
                check(false, "sensitive extension accepted: " + key);
            } catch (InvalidDataException e) { check(e.Message == "rejected_sensitive_key", "sensitive frame rejected with reason: " + key); }
            check(rejected.Snapshot().Status == "unavailable", "rejected frame never replaces snapshot");
        }
        foreach (var value in new[] { new string('x', 257), "bad\nvalue" }) {
            using var rejected = new DiagnosticContextFeed(id);
            try { rejected.Apply(Reply(1, a with { Fields = new(a.Fields) { ["detail"] = new(value, "current", "") } }), utc, utc, 0); check(false, "unbounded value accepted"); }
            catch (InvalidDataException) { check(true, "wire length/control limits enforced before dropping extensions"); }
        }
        using (var rejected = new DiagnosticContextFeed(id)) {
            var excessive = new Dictionary<string, ContextValue>(a.Fields);
            for (var i = 15; i < 65; i++) excessive["future_" + i] = new("x", "current", "");
            try { rejected.Apply(Reply(1, a with { Fields = excessive }), utc, utc, 0); check(false, "65 fields accepted"); }
            catch (InvalidDataException) { check(true, "65 fields exceed wire snapshot budget"); }
            foreach (var kind in new[] { "Bad-Kind", new string('a', 49), "line\nbreak" }) {
                try { rejected.Apply(Reply(1, a, new ContextEvent(1, kind, a)), utc, utc, 0); check(false, "invalid event kind accepted"); }
                catch (InvalidDataException) { check(true, "event kind grammar/length enforced"); }
            }
        }
        var nested = JsonSerializer.Serialize(Reply(1, a), CoreJson.Default.ContextReply).Replace("\"Fields\":{", "\"Fields\":{\"detail\":{\"Value\":null,\"Status\":\"unavailable\",\"Reason\":\"\",\"nested\":{\"ticket\":\"DO-NOT-PERSIST\"}},");
        try { _ = JsonSerializer.Deserialize(nested, CoreJson.Default.ContextReply); check(false, "nested unknown content accepted"); }
        catch (JsonException) { check(true, "nested unmapped context members rejected by AOT wire parser"); }
        using (var clocks = new DiagnosticContextFeed(id)) {
            clocks.Apply(Reply(1, a), utc, utc.AddMinutes(1), 30);
            check(clocks.Snapshot().Clock is { Status: "local_clock_changed", OffsetMs: null }, "local clock jumps are not reported as server offset");
        }
        var stale = feed.MarkUnavailable("request_failed");
        check(stale.Status == "last_known" && stale.Fields["character_name"].Status == "last_known" && stale.ObservedAt is not null, "failed refresh retains explicitly aged identity and observation time");
        using var other = new DiagnosticContextFeed(Guid.NewGuid().ToString("N"), "server_not_supported");
        check(other.Snapshot().Fields.Values.All(v => v.Value is null) && other.Snapshot().Status == "unavailable", "unsupported server exports explicit unavailable fields without another client's data");
        var disconnected = reconnect with { Status = "last_known", Fields = reconnect.Fields.ToDictionary(p => p.Key, p => p.Value.Value is null ? p.Value : p.Value with { Status = "last_known" }) };
        var updates = feed.Apply(Reply(5, disconnected, new ContextEvent(5, "business_disconnect", disconnected)), utc, utc, 0);
        var context = updates.Single().Context;
        var root = Path.Combine(temp, "context-log"); var store = new DiagnosticStorage(root);
        var sid = Guid.NewGuid().ToString("N");
        var job = DiagnosticChecks.Job(sid) with { Summary = DiagnosticChecks.Job(sid).Summary with { Context = context, CorrelationId = id }, Lines = [] };
        DiagnosticLine Line(long seq, string reason) {
            var row = new DiagnosticRecord(seq, utc.ToString("O"), seq, "event", "server", sid, 0, "ok", new() { ["exit_code"] = new(0) }, reason, Context: context);
            return new([.. JsonSerializer.SerializeToUtf8Bytes(row, DiagnosticJson.Default.DiagnosticRecord), 10], seq, false, "event");
        }
        store.Save(job with { Lines = [Line(1, "business_disconnect"), Line(2, "game_exit")], CriticalTail = true });
        var exported = store.Export(sid, Path.Combine(temp, "character-context-synthetic.zip"));
        var text = DiagnosticChecks.Text(exported.Path);
        check(text.Contains("character_name") && text.Contains("business_disconnect") && text.Contains("cards_revealed") && !text.Contains("read_token"), "private support log keeps character and business disconnect despite exit zero, without credentials");
        var unknownContext = context with { Fields = new(context.Fields) { ["detail"] = new("bearer-DO-NOT-PERSIST", "current", "") } };
        var unknownId = Guid.NewGuid().ToString("N");
        var unknownJob = DiagnosticChecks.Job(unknownId) with { Summary = DiagnosticChecks.Job(unknownId).Summary with { Context = unknownContext }, Lines = [] };
        store.Save(unknownJob);
        var unknownExport = store.Export(unknownId, Path.Combine(temp, "unknown-context.zip"));
        check(!DiagnosticChecks.Text(unknownExport.Path).Contains("DO-NOT-PERSIST") && DiagnosticChecks.Text(unknownExport.Path).Contains("unknown_field_count\":1"), "storage and export independently project unknown context values");
        var malformedExport = context with { Fields = new(context.Fields) { ["character_id"] = new("unexpected free text", "current", ""),
            ["map_id"] = new("1", "current", "free form reason") } };
        var projected = DiagnosticContextPolicy.Project(malformedExport);
        check(projected.Fields["character_id"].Value is null && projected.Fields["map_id"].Value is null,
            "known context fields enforce type and reason grammar independently of wire validation");
        check(Directory.GetFiles(root).All(path => !DiagnosticChecks.Text(path).Contains("DO-NOT-PERSIST")), "no unknown credential payload reaches disk");
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../scripts/analyze_diagnostics.py"));
        var analyzerStart = new ProcessStartInfo("python") { ArgumentList = { script, exported.Path }, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true };
        analyzerStart.Environment["PYTHONIOENCODING"] = "utf-8";
        using var analyzer = Process.Start(analyzerStart)!;
        var output = await analyzer.StandardOutput.ReadToEndAsync(); var error = await analyzer.StandardError.ReadToEndAsync(); await analyzer.WaitForExitAsync();
        check(analyzer.ExitCode == 0, "real exported doctor schema 6 accepted by analyzer: " + error);
        using var analysis = JsonDocument.Parse(output);
        check(analysis.RootElement.GetProperty("outcome").GetProperty("state").GetString() == "business_disconnected" && analysis.RootElement.GetProperty("support_summary").GetProperty("event_beijing").GetString()!.EndsWith("+08:00"), "support summary identifies business disconnect, character and Beijing time");
        var target = Environment.GetEnvironmentVariable("PURPLEMAGIC_CONTEXT_SAMPLE");
        if (!string.IsNullOrEmpty(target)) File.Copy(exported.Path, target, true);
        var wireFixture = Environment.GetEnvironmentVariable("PURPLEMAGIC_CONTEXT_WIRE_FIXTURE");
        if (!string.IsNullOrEmpty(wireFixture)) {
            var wire = JsonSerializer.Deserialize(File.ReadAllBytes(wireFixture), CoreJson.Default.ContextReply)!;
            using var interop = new DiagnosticContextFeed(wire.Correlation_id);
            var serverUtc = DateTimeOffset.Parse(wire.Server_sent_utc);
            interop.Apply(wire, serverUtc, serverUtc, 0);
            check(interop.Snapshot().Fields["character_name"].Value == "Fixture B" && interop.Snapshot().Fields["settlement_phase"].Value == "cards_revealed", "actual Go HTTP response deserializes through NativeAOT C# contract and retains B disconnect");
        }
    }

    private static async Task CheckNegotiation(ContextReply reply, Action<bool, string> check)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var endpoint = "https://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        var profile = new PlayerProfile(endpoint, Convert.ToHexString(SHA256.HashData(certificate.RawData)), "", "", "", 0, "", "", "");
        var grant = new DiagnosticGrant(1, reply.Correlation_id, new('a', 64), DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () => {
            using var tcp = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = new SslStream(tcp.GetStream());
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token);
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            check(await reader.ReadLineAsync(timeout.Token) == "POST /api/diagnostics/context HTTP/1.1", "real context endpoint requested");
            var headers = new List<string>();
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } header) headers.Add(header);
            check(headers.Contains("X-PM-Diagnostics-Capabilities: context-v2"), "real pinned TLS request negotiates context-v2");
            var body = JsonSerializer.SerializeToUtf8Bytes(reply, CoreJson.Default.ContextReply);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
        });
        using var api = new DiagnosticContextApi(profile, grant);
        var response = await api.Read(0, timeout.Token);
        await server;
        check(response.Snapshot.Fields.Count == 15, "legacy server response passes actual HTTP/AOT decode path");
    }
}
