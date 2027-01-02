using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DualFusion;

// Explicit DTOs replacing anonymous types in DebugReport exports and Smoke fixtures
// so every field name, order, and JSON shape remains 100% identical without reflection.
internal sealed record DebugThemeSnapshot(
    string Font,
    int Palette,
    uint Custom,
    bool FollowSystem,
    int Transparency,
    int Frost,
    bool PointerLight,
    bool AutoDim,
    int Dim,
    bool HasPicture);

internal sealed record DebugProfileSnapshot(int Index, Profile Options);

internal sealed record DebugSettingsSnapshot(
    bool Auto,
    bool KeepRunning,
    GeneralOptions General,
    bool StartAtLogin,
    UpdateOptions Updates,
    bool? AlwaysAdmin,
    bool Manage,
    TriggerPair Triggers,
    DebugThemeSnapshot Theme,
    DebugProfileSnapshot[] Profiles,
    string[] Sources,
    string[] Targets,
    Dictionary<int, string> Keyboard);

internal sealed record DebugSystemInfo(
    string Version,
    string Windows,
    Architecture OS,
    Architecture Process,
    string Runtime,
    string Language,
    string Culture,
    int LogicalProcessors,
    long MemoryAvailableToGC,
    long ManagedBytes,
    long WorkingSet64,
    long PrivateMemorySize64,
    int HandleCount,
    long UptimeSeconds,
    bool Elevated,
    bool? GuideButton,
    int ThreadCount = 0,
    int GcGen0 = 0,
    int GcGen1 = 0,
    int GcGen2 = 0,
    long TotalProcessorTimeMs = 0,
    int ForegroundTrackedHandles = 0);

internal sealed record DebugComponentState(string Name, string Feature, string State);

internal sealed record DebugSonyInterface(
    string Vendor,
    string Product,
    int InputBytes,
    int OutputBytes,
    bool PhysicalBusDetected,
    bool HidHideAttached,
    string? ContainerAlias);

internal sealed record DebugDevicesInfo(
    List<DebugSonyInterface> SonyInterfaces,
    int? XInputSlotsUsed,
    string? ControllerAudio,
    AudioEndpointDiagnostic[] AudioEndpoints,
    List<string> Errors);

internal sealed record DebugBtSnapshot(
    bool IsOpusAvailable,
    string OpusVersion,
    bool AsyncWritePoolActive,
    bool VoiceCoilActive,
    bool AudioStreaming,
    bool MicDuplexActive,
    long Packets31,
    long Packets32,
    long Packets39,
    int RingLevelMs,
    long AudioUnderruns,
    long AudioTrims,
    long WriteDrops,
    long WriteErrors,
    string LastWriteError);

internal sealed record DebugStatusSnapshot(
    string Model,
    string Connection,
    int Rate,
    bool? FullReport,
    int? Battery,
    bool? Charging,
    bool Paused,
    bool Manage,
    bool Managed,
    bool Released,
    OutputMode Requested,
    OutputMode UsbMode,
    OutputMode? BluetoothMode,
    string Actual,
    int ActiveIndex,
    int EditingIndex,
    bool XboxOneGipActive,
    bool XboxOneGipFallback,
    bool UsbAudioBridgeActive,
    BtAudioRoute BtAudioRoute,
    bool AllowBtMic,
    string BtRadio,
    bool BtAntiSniffEnabled,
    long BtKeepAliveSent,
    long BtEnhancedRetries,
    string? BtPollingIssue,
    string UsbipFilter,
    string Overclock,
    DebugBtSnapshot? BtDebug,
    bool GameBar,
    bool Auto,
    bool KeepRunning,
    bool? AlwaysAdmin,
    string Theme,
    double Scale,
    string Note,
    string Warning);

internal sealed record DebugOperationRow(
    DateTimeOffset At,
    DateTimeOffset? Received,
    DateTimeOffset? Submitted,
    OutputMode Mode,
    string Raw,
    string Mapped);

internal sealed record DebugManifest(
    int Format,
    string Version,
    DateTimeOffset Created,
    bool OriginalLogs,
    Dictionary<string, string> Logs,
    int? OperationCount,
    long? Discarded);

internal sealed record SmokeReleaseAsset(
    string name,
    int size,
    string digest,
    string browser_download_url);

internal sealed record SmokeReleasePayload(
    string tag_name,
    bool draft,
    bool prerelease,
    SmokeReleaseAsset[] assets);

// Default compact JSON context for WinUI persistence types (theme.json, general.json, updates.json)
// and smoke-test release payload fixture.
[JsonSerializable(typeof(Appearance))]
[JsonSerializable(typeof(GeneralOptions))]
[JsonSerializable(typeof(UpdateOptions))]
[JsonSerializable(typeof(SmokeReleasePayload))]
internal sealed partial class AppJsonContext : JsonSerializerContext;

// Indented JSON context for DebugReport bundle entries: preserves read-only properties,
// serializes all enums as strings via statically generated converters, and leaves CJK text unescaped.
[JsonSourceGenerationOptions(
    WriteIndented = true,
    IgnoreReadOnlyProperties = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(DebugSettingsSnapshot))]
[JsonSerializable(typeof(DebugSystemInfo))]
[JsonSerializable(typeof(DebugComponentState[]))]
[JsonSerializable(typeof(DebugDevicesInfo))]
[JsonSerializable(typeof(DebugStatusSnapshot))]
[JsonSerializable(typeof(DebugManifest))]
internal sealed partial class DebugJsonContext : JsonSerializerContext
{
    internal static DebugJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        IgnoreReadOnlyProperties = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}

// Compact single-line JSON context for DebugReport logs/operations.log (JSONL, string enums, unescaped CJK).
[JsonSourceGenerationOptions(
    WriteIndented = false,
    IgnoreReadOnlyProperties = false,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(DebugOperationRow))]
internal sealed partial class DebugLineJsonContext : JsonSerializerContext
{
    internal static DebugLineJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = false,
        IgnoreReadOnlyProperties = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
