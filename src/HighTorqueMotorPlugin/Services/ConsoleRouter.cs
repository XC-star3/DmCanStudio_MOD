using HighTorqueMotorPlugin.Protocol;

namespace HighTorqueMotorPlugin.Services;

public enum ConsoleCommandKind
{
    MotorText,
    ToolsInit,
    ToolsId,
    ToolsCali,
    ToolsSave,
    ToolsZero,
    ToolsReset,
    ToolsStop,
    Invalid
}

public sealed record ParsedConsoleCommand(
    ConsoleCommandKind Kind,
    byte? TargetMotorId,
    bool Broadcast,
    string Payload,
    byte? NewMotorId = null,
    bool SkipBaseCheck = false,
    string? Error = null);

/// <summary>
/// Parses ht_motor_debug_pro console syntax:
///   - "1>help" / "1 help"   -> route "help" to motor 1
///   - "A>stop"              -> broadcast "stop" to all managed motors
///   - "tools init"          -> scan motors
///   - "tools id 3"          -> change selected/prefixed motor ID to 3
///   - "tools cali"          -> run calibration sequence
///   - "tools save|zero|reset|stop" -> quick system actions
/// </summary>
public static class ConsoleRouter
{
    public static ParsedConsoleCommand Parse(string input, byte defaultMotorId)
    {
        var trimmed = (input ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new(ConsoleCommandKind.Invalid, null, false, string.Empty, Error: "Empty command.");

        byte? targetId = defaultMotorId;
        var broadcast = false;
        var body = trimmed;

        var gtIdx = trimmed.IndexOf('>');
        if (gtIdx > 0)
        {
            var prefix = trimmed[..gtIdx].Trim();
            body = trimmed[(gtIdx + 1)..].Trim();
            if (prefix.Equals("A", StringComparison.OrdinalIgnoreCase))
            {
                broadcast = true;
                targetId = null;
            }
            else if (byte.TryParse(prefix, out var parsedId) && parsedId is >= HighTorqueProtocol.MotorIdMin and <= HighTorqueProtocol.MotorIdMax)
            {
                targetId = parsedId;
            }
            else
            {
                return new(ConsoleCommandKind.Invalid, null, false, body, Error: $"Invalid motor prefix '{prefix}>'. Use 1..126 or A>.");
            }
        }
        else
        {
            // Also support space-separated motor prefix: "1 help" or "A stop"
            var spIdx = trimmed.IndexOf(' ');
            if (spIdx > 0)
            {
                var first = trimmed[..spIdx];
                var rest = trimmed[(spIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(rest))
                {
                    if (first.Equals("A", StringComparison.OrdinalIgnoreCase))
                    {
                        broadcast = true;
                        targetId = null;
                        body = rest;
                    }
                    else if (byte.TryParse(first, out var parsedId) && parsedId is >= HighTorqueProtocol.MotorIdMin and <= HighTorqueProtocol.MotorIdMax)
                    {
                        targetId = parsedId;
                        body = rest;
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(body))
            return new(ConsoleCommandKind.Invalid, targetId, broadcast, string.Empty, Error: "Missing command after prefix.");

        if (body.Equals("tools", StringComparison.OrdinalIgnoreCase)
            || body.StartsWith("tools ", StringComparison.OrdinalIgnoreCase))
        {
            var parts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                return new(ConsoleCommandKind.Invalid, targetId, broadcast, body, Error: "Usage: tools <init|id|cali|save|zero|reset|stop>");

            var sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "init":
                    return new(ConsoleCommandKind.ToolsInit, null, false, body);

                case "id":
                    if (broadcast)
                        return new(ConsoleCommandKind.Invalid, null, false, body, Error: "tools id does not support broadcast (A>).");
                    if (parts.Length < 3 || !byte.TryParse(parts[2], out var newId)
                        || newId is < HighTorqueProtocol.MotorIdMin or > HighTorqueProtocol.MotorIdMax)
                    {
                        return new(ConsoleCommandKind.Invalid, targetId, false, body, Error: "Usage: tools id <1..126>");
                    }
                    return new(ConsoleCommandKind.ToolsId, targetId, false, body, NewMotorId: newId);

                case "cali":
                    var noBase = parts.Length >= 3 && parts[2].Equals("no_base", StringComparison.OrdinalIgnoreCase);
                    return new(ConsoleCommandKind.ToolsCali, targetId, broadcast, body, SkipBaseCheck: noBase);

                case "save":
                    return new(ConsoleCommandKind.ToolsSave, targetId, broadcast, body);

                case "zero":
                    return new(ConsoleCommandKind.ToolsZero, targetId, broadcast, body);

                case "reset":
                    return new(ConsoleCommandKind.ToolsReset, targetId, broadcast, body);

                case "stop":
                    return new(ConsoleCommandKind.ToolsStop, targetId, broadcast, body);

                default:
                    return new(ConsoleCommandKind.Invalid, targetId, broadcast, body, Error: $"Unknown tools subcommand '{sub}'.");
            }
        }

        return new(ConsoleCommandKind.MotorText, targetId, broadcast, body);
    }
}
