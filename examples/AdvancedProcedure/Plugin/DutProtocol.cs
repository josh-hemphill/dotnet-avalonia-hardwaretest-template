using System.Globalization;
using System.Text.RegularExpressions;

namespace HardwareTest.Examples.AdvancedProcedure;

public sealed record DutIdentity(string Manufacturer, string Model, string Serial, string Revision);
public enum DutStatus { Ready, Busy, Fault }
public sealed class DutRejectedException(string code) : Exception($"DUT rejected the request: {code}") { public string Code { get; } = code; }
public sealed class DutParseException(string message) : Exception(message);

/// <summary>Example product grammar only; the neutral IO package contains no DUT commands.</summary>
internal static partial class DutProtocol
{
    internal static void CheckReply(string reply)
    {
        if (reply.StartsWith("ERR ", StringComparison.Ordinal))
        {
            var code = reply[4..];
            if (code.Length is >= 1 and <= 32 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or ':'))
                throw new DutRejectedException(code);
            throw new DutParseException("Malformed complete DUT rejection reply.");
        }
    }
    internal static DutIdentity Identity(string reply)
    {
        CheckReply(reply); var parts = reply.Split(',');
        if (parts.Length != 4 || parts.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 128)) throw new DutParseException("Expected four nonempty identity fields.");
        return new(parts[0], parts[1], parts[2], parts[3]);
    }
    internal static bool Pong(string reply) { CheckReply(reply); return reply == "PONG" ? true : throw new DutParseException("Expected PONG."); }
    internal static DutStatus Status(string reply)
    { CheckReply(reply); return reply switch { "READY" => DutStatus.Ready, "BUSY" => DutStatus.Busy, "FAULT" => DutStatus.Fault, _ => throw new DutParseException("Unknown DUT status.") }; }
    [GeneratedRegex(@"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalToken();
    internal static double Current(string reply)
    {
        CheckReply(reply);
        return reply.Length <= 128 && DecimalToken().IsMatch(reply)
            && double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : throw new DutParseException("Expected a finite invariant current in amperes.");
    }
    internal static uint Counter(string reply)
    {
        CheckReply(reply);
        return reply.Length is >= 1 and <= 10 && reply.All(char.IsAsciiDigit)
            && uint.TryParse(reply, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : throw new DutParseException("Expected an unsigned 32-bit decimal counter.");
    }
    internal static string MockReply(string command) => command switch
    {
        "*IDN?" => "Example Instruments,Signal Board,SIM-001,1.0",
        "PING" => "PONG",
        "STATUS?" => "READY",
        "SENSOR:CURRENT?" => "0.496",
        "COUNTER?" => "1036",
        _ => "ERR UNKNOWN_COMMAND",
    };
}
