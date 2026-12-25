using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DualFusion;

internal sealed record AudioEndpointDiagnostic(
    string Flow,
    string State,
    string Model,
    string Name,
    bool? IsPhysical,
    int Channels,
    string ChannelMask,
    bool Quadraphonic,
    int VolumePercent,
    bool? Muted,
    string? ContainerAlias);

// Default compact JSON context for core persistence types (hidhide-session.json, adaptive-triggers.json,
// and deserializing profiles.json / single-profile JSON with default System.Text.Json semantics).
[JsonSerializable(typeof(HideChange))]
[JsonSerializable(typeof(TriggerPair))]
[JsonSerializable(typeof(Profile))]
[JsonSerializable(typeof(Settings))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;

// Indented JSON context matching Settings.Format (WriteIndented = true, IgnoreReadOnlyProperties = true,
// JavaScriptEncoder.UnsafeRelaxedJsonEscaping so CJK profile names & paths are written unescaped).
[JsonSourceGenerationOptions(
    WriteIndented = true,
    IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(Profile))]
internal sealed partial class ProfilesJsonContext : JsonSerializerContext
{
    internal static ProfilesJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        IgnoreReadOnlyProperties = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
