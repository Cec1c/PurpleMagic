using System.Text.Json;
using System.Text.RegularExpressions;
using ServerS5A3;

namespace Dnf90.Launcher.Diagnostics;

// Wire extensions are bounded but never become export fields implicitly.
internal static class DiagnosticContextPolicy
{
    private static readonly Regex Sensitive = new("token|secret|password|passwd|pwd|cookie|auth|credential|ticket|private_key|session_key|api_key|dsn|command_line|arguments|login_request_body|chat|account", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Numbers = ["character_id", "character_generation", "channel_id", "party_id", "party_generation", "dungeon_id", "map_id", "town_return_req_msg_id", "party_udp_advertised_port", "party_udp_forwarded_pkts", "party_udp_received_pkts", "party_udp_rejected_source", "party_udp_unlearned_peer"];
    private static readonly HashSet<string> Booleans = ["boss_dead", "town_return_pending", "town_scene_tail_deferred", "party_udp_relay_ready", "party_udp_learned"];
    private static readonly HashSet<string> Identifiers = ["connection_id", "instance_id", "room", "settlement_phase", "business_state", "reason_code", "party_udp_mode"];
    internal static bool IsSensitive(string key) => Sensitive.IsMatch(key);
    internal static bool IsAllowed(string key) => key == "character_name" || Numbers.Contains(key) || Booleans.Contains(key) || Identifiers.Contains(key);
    internal static DiagnosticContext Project(DiagnosticContext context)
    {
        var fields = new Dictionary<string, ContextValue>();
        var unknown = context.UnknownFieldCount;
        foreach (var (key, field) in context.Fields) {
            if (IsSensitive(key)) throw new InvalidDataException("rejected_sensitive_key");
            if (!IsAllowed(key)) { unknown++; continue; }
            var value = field.Value;
            var valid = value is null || (Numbers.Contains(key) ? Regex.IsMatch(value, "^[0-9]{1,20}$") :
                Booleans.Contains(key) ? value is "true" or "false" :
                Identifiers.Contains(key) ? Regex.IsMatch(value, "^[A-Za-z0-9_./:-]{1,64}$") : value.Length <= 64 && !value.Any(char.IsControl));
            valid = valid && field.Status is "current" or "last_known" or "unavailable" &&
                field.Reason is not null && field.Reason.Length <= 64 && field.Reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') &&
                (value is null || !value.Any(char.IsControl)) &&
                (field.Status == "unavailable") == (value is null);
            fields[key] = valid ? field : new(null, "unavailable", "invalid_value");
        }
        return context with { Fields = fields, UnknownFieldCount = unknown };
    }

    // Export also checks old/recovered bytes, independently of live ingestion.
    internal static void CheckJson(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject()) {
                if (IsSensitive(field.Name) || field.Name is "install_path" or "sensitive_command_line")
                    throw new InvalidDataException("rejected_sensitive_key");
                if (field.Name == "context" && field.Value.ValueKind == JsonValueKind.Object && field.Value.TryGetProperty("fields", out var contextFields))
                    foreach (var contextField in contextFields.EnumerateObject())
                        if (!IsAllowed(contextField.Name)) throw new InvalidDataException("unapproved_context_field");
                CheckJson(field.Value);
            }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CheckJson(item);
    }
}
