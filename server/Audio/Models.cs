namespace AudioDeck.Audio;

public sealed record AudioDeviceDto(
    string Id,
    string Name,
    string ShortName,
    string Flow,
    bool IsDefaultConsole,
    bool IsDefaultMultimedia,
    bool IsDefaultCommunications,
    bool IsDefault
);

public sealed record MasterStateDto(
    string? DeviceId,
    string DeviceName,
    double Volume,
    double VolumeDb,
    double MinDb,
    double MaxDb,
    bool Muted,
    bool Dimmed,
    double? PreDimVolume,
    double Peak,
    double PeakL,
    double PeakR
);

public sealed record MicStateDto(
    string? DeviceId,
    string DeviceName,
    double Volume,
    double VolumeDb,
    double MinDb,
    double MaxDb,
    double MaxVolume,
    double BoostStepPct,
    string BoostMode,
    bool Muted,
    double Peak,
    bool ProbeActive
);

public sealed record AudioSessionDto(
    string Key,
    uint ProcessId,
    uint[] ProcessIds,
    string Name,
    string Executable,
    double Volume,
    bool Muted,
    double Peak,
    string State,
    bool IsSystemSounds,
    string DeviceId,
    string DeviceName,
    bool IsOnDefaultDevice
);

public sealed record PresetDto(
    string Id,
    string Name,
    string? OutputId,
    string? OutputName,
    string? InputId,
    string? InputName,
    string CreatedAt
);

public sealed record PolicySyncInfoDto(
    bool Available,
    string Variant,
    bool SyncAllApps,
    string? LastSyncMessage,
    string? LastSyncAt
);

public sealed record ExtraOutputDto(
    string DeviceId,
    string Name,
    string ShortName,
    double Volume,
    double VolumeDb,
    bool Muted,
    double Peak,
    bool RoutingActive
);

public sealed record ExtraInputDto(
    string DeviceId,
    string Name,
    string ShortName,
    double Volume,
    double VolumeDb,
    double MaxVolume,
    double BoostStepPct,
    string BoostMode,
    bool Muted,
    double Peak
);

public sealed record ExtraChannelTickDto(
    double Volume,
    double VolumeDb,
    bool Muted,
    double Peak,
    bool RoutingActive
);

public sealed record FullStateDto(
    List<AudioDeviceDto> Outputs,
    List<AudioDeviceDto> Inputs,
    MasterStateDto Master,
    MicStateDto Mic,
    List<ExtraOutputDto> ExtraOutputs,
    List<ExtraInputDto> ExtraInputs,
    List<AudioSessionDto> Sessions,
    List<PresetDto> Presets,
    PolicySyncInfoDto PolicySync,
    long StateVersion,
    string Timestamp
);

public sealed record MeterTickDto(
    double MasterPeak,
    double MasterPeakL,
    double MasterPeakR,
    double MicPeak,
    double MasterVolume,
    double MasterVolumeDb,
    bool MasterMuted,
    bool MasterDimmed,
    double MicVolume,
    double MicVolumeDb,
    double MicMaxVolume,
    double MicBoostStepPct,
    string MicBoostMode,
    bool MicMuted,
    bool MicProbeActive,
    Dictionary<string, ExtraChannelTickDto> ExtraOutputTicks,
    Dictionary<string, ExtraChannelTickDto> ExtraInputTicks,
    Dictionary<string, double> SessionPeaks,
    long StateVersion
);

public sealed record SwitchRequest(
    string Flow,
    string DeviceId,
    bool? SyncAllApps
);

public sealed record MasterRequest(
    double? Volume,
    bool? Muted,
    bool? Dimmed
);

public sealed record MicRequest(
    double? Volume,
    bool? Muted,
    bool? Probe
);

public sealed record SessionRequest(
    string Key,
    double? Volume,
    bool? Muted
);

public sealed record SettingsRequest(
    bool? SyncAllApps
);

public sealed record CreatePresetRequest(
    string Name,
    string? OutputId,
    string? InputId
);

public sealed record SyncResultDto(
    bool Ok,
    int ClearedSessions,
    string Method,
    string Message
);

public sealed record WindowControlRequest(
    string? Action,
    bool? Pinned,
    int? Height
);

public sealed record MultiDeviceToggleRequest(
    string DeviceId,
    bool Enabled
);

public sealed record DeviceChannelRequest(
    string DeviceId,
    double? Volume,
    bool? Muted
);
