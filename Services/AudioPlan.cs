using System;
using System.Collections.Generic;
using System.Linq;

namespace ClipJoin.Services;

/// <summary>
/// What to do with the audio of a single episode while remuxing it into the intermediate TS.
/// </summary>
public enum AudioAction
{
    /// <summary>The episode has no audio and no other episode does either – nothing to do.</summary>
    None,
    /// <summary>Audio already matches the merged track – lossless stream copy.</summary>
    Copy,
    /// <summary>Audio differs from the merged track – re-encode (audio only) to the target format.</summary>
    Transcode,
    /// <summary>The episode has no audio but others do – synthesise silence so the track stays continuous.</summary>
    Silence
}

/// <summary>The single audio format every episode must have before the TS segments are concatenated.</summary>
public sealed record AudioTarget(int SampleRate, int Channels)
{
    public int BitrateKbps => Channels >= 2 ? 128 : 80;
    public string ChannelLayout => Channels >= 2 ? "stereo" : "mono";
    public override string ToString() => $"AAC-LC/{SampleRate}Hz/{Channels}ch";
}

/// <summary>
/// Decides, per episode, whether its audio can be stream-copied or must be normalised.
///
/// A merged MP4 holds exactly one audio track whose parameters are declared once (taken from
/// the first episode). Raw-copying episodes with a different codec profile / sample rate /
/// channel layout into that track yields data that cannot be decoded with the declared
/// parameters – the container looks fine but the audio is garbage or silent.
///
/// Strategy ("normalise the minority"): if every episode already shares identical audio
/// parameters, copy everything (lossless, fastest). Otherwise pick the dominant AAC-LC format
/// as the target, copy the episodes that already match it and re-encode only the outliers.
/// </summary>
public sealed class AudioPlan
{
    public IReadOnlyList<AudioAction> Actions { get; }
    public AudioTarget? Target { get; }

    /// <summary>True when at least one episode has an audio stream.</summary>
    public bool HasAudio { get; }

    /// <summary>True when this plan re-encodes every episode (last-resort safe mode).</summary>
    public bool IsForced { get; }

    /// <summary>Human-readable description for the session log / UI.</summary>
    public string Summary { get; }

    public int AdjustedCount => Actions.Count(a => a is AudioAction.Transcode or AudioAction.Silence);

    private AudioPlan(IReadOnlyList<AudioAction> actions, AudioTarget? target, bool hasAudio, bool isForced, string summary)
    {
        Actions = actions;
        Target = target;
        HasAudio = hasAudio;
        IsForced = isForced;
        Summary = summary;
    }

    public static AudioPlan Create(IReadOnlyList<AudioStreamInfo?> audios, bool forceTranscodeAll = false)
    {
        var present = audios.Where(a => a != null).Select(a => a!).ToList();

        if (present.Count == 0)
        {
            return new AudioPlan(
                audios.Select(_ => AudioAction.None).ToList(), null,
                hasAudio: false, isForced: false, "所有分集均无音轨");
        }

        var homogeneous = present.Count == audios.Count && present.Distinct().Count() == 1;
        if (homogeneous && !forceTranscodeAll)
        {
            return new AudioPlan(
                audios.Select(_ => AudioAction.Copy).ToList(),
                new AudioTarget(present[0].SampleRate, Math.Max(1, present[0].Channels)),
                hasAudio: true, isForced: false,
                $"全部 {audios.Count} 集音频参数一致 ({present[0]})，无损拷贝");
        }

        var target = PickTarget(present);
        var actions = audios.Select(a =>
        {
            if (a == null) return AudioAction.Silence;
            if (forceTranscodeAll) return AudioAction.Transcode;
            return a.IsAacLc && a.SampleRate == target.SampleRate && a.Channels == target.Channels
                ? AudioAction.Copy
                : AudioAction.Transcode;
        }).ToList();

        var distribution = string.Join("；", audios
            .GroupBy(a => a?.ToString() ?? "无音轨")
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key} ×{g.Count()}"));

        var summary = forceTranscodeAll
            ? $"安全模式：全部 {audios.Count} 集音频统一重编码为 {target}（原分布：{distribution}）"
            : $"检测到音频参数不一致（{distribution}），统一为 {target}："
              + $"{actions.Count(x => x == AudioAction.Copy)} 集无损拷贝，"
              + $"{actions.Count(x => x == AudioAction.Transcode)} 集重编码"
              + (actions.Contains(AudioAction.Silence)
                  ? $"，{actions.Count(x => x == AudioAction.Silence)} 集无音轨补静音"
                  : "");

        return new AudioPlan(actions, target, hasAudio: true, isForced: forceTranscodeAll, summary);
    }

    /// <summary>
    /// Picks the output format: the most common AAC-LC (rate, channels) combination so that the
    /// fewest episodes need re-encoding. Channels are capped at stereo. If no episode is AAC-LC,
    /// falls back to the most common sample rate (at least 44.1 kHz) and the widest layout.
    /// </summary>
    private static AudioTarget PickTarget(IReadOnlyList<AudioStreamInfo> present)
    {
        var lc = present.Where(a => a.IsAacLc && a.SampleRate > 0 && a.Channels > 0).ToList();
        if (lc.Count > 0)
        {
            var best = lc
                .GroupBy(a => (Rate: a.SampleRate, Ch: Math.Min(a.Channels, 2)))
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key.Rate)
                .ThenByDescending(g => g.Key.Ch)
                .First().Key;
            return new AudioTarget(best.Rate, best.Ch);
        }

        var rate = present
            .Where(a => a.SampleRate > 0)
            .GroupBy(a => a.SampleRate)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Key)
            .Select(g => g.Key)
            .FirstOrDefault();
        rate = Math.Max(rate, 44100);

        var channels = present.Max(a => Math.Min(a.Channels, 2));
        return new AudioTarget(rate, channels > 0 ? channels : 2);
    }
}
