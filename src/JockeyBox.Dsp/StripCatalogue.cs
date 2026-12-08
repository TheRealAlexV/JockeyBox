namespace JockeyBox.Dsp;

using JockeyBox.Dsp.Reverb;

/// <summary>How a control is presented and edited.</summary>
public enum ControlKind
{
    Continuous,
    Toggle,
    Choice,
}

/// <summary>
/// Metadata for one strip parameter: how it is presented, its range, and the pair of
/// delegates that read and write the field on the immutable <see cref="StripParameters"/>.
/// A toggle crosses the API as a boolean but is stored as 1/0 here.
/// </summary>
public sealed record ParamDef(
    string Name,
    string Label,
    string Group,
    ControlKind Kind,
    double Min,
    double Max,
    double Step,
    double Default,
    string Unit,
    System.Func<StripParameters, double> Get,
    System.Func<StripParameters, double, StripParameters> Set);

/// <summary>
/// The single catalogue of strip parameters, and the only place that knows how to read or
/// write one named field of <see cref="StripParameters"/>. The HTTP router, the mixer's
/// guarded write path and the channel-strip view models all resolve fields through it, so
/// "advertised" and "writable" cannot drift apart.
/// </summary>
public static class StripCatalogue
{
    /// <summary>Every parameter, in advertised order. Ids are unique.</summary>
    public static IReadOnlyList<ParamDef> All => Definitions;

    // Iterated by index: the guarded-write path resolves a parameter on the audio thread, and
    // enumerating through the interface boxes an enumerator per lookup.
    private static readonly ParamDef[] Definitions = Build();

    /// <summary>
    /// Resolve one id. <c>eq.band3.gain</c> is accepted as an alias of <c>eq.band3</c>:
    /// the short form is what presets and the docs use, the long form is what a full id
    /// suggests. Returns null for an unknown id.
    /// </summary>
    public static ParamDef? Find(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;

        ParamDef[] all = Definitions;
        for (int i = 0; i < all.Length; i++)
        {
            if (string.Equals(all[i].Name, id, System.StringComparison.OrdinalIgnoreCase)) return all[i];
        }

        const string GainSuffix = ".gain";
        if (id.EndsWith(GainSuffix, System.StringComparison.OrdinalIgnoreCase))
        {
            string shortName = id[..^GainSuffix.Length];
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].Name, shortName, System.StringComparison.OrdinalIgnoreCase))
                    return all[i];
            }
        }

        return null;
    }

    /// <summary>Read one named field. Throws for an unknown id.</summary>
    public static double Read(string id, StripParameters parameters) => Require(id).Get(parameters);

    /// <summary>Write one named field and return the new record. Throws for an unknown id.</summary>
    public static StripParameters Write(string id, StripParameters parameters, double value) =>
        Require(id).Set(parameters, value);

    private static ParamDef Require(string id) =>
        Find(id) ?? throw new System.ArgumentException($"unknown strip parameter '{id}'", nameof(id));

    private static ParamDef[] Build()
    {
        var definitions = new List<ParamDef>
        {
            new("bypass", "Bypass", "Strip", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.MasterBypass ? 1 : 0,
                (p, v) => p with { MasterBypass = v > 0.5 }),

            new("in.gain", "Input gain", "Strip", ControlKind.Continuous,
                StripParameters.MinInputGainDb, StripParameters.MaxInputGainDb, 0.5, 0, "dB",
                p => p.InputGainDb,
                (p, v) => p with { InputGainDb = v }),

            new("denoise.on", "Denoise", "Noise", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.Noise.Enabled ? 1 : 0,
                (p, v) => p with { Noise = p.Noise with { Enabled = v > 0.5 } }),

            new("denoise.mix", "Denoise mix", "Noise", ControlKind.Continuous,
                NoiseSuppressionParameters.MinMix, NoiseSuppressionParameters.MaxMix, 0.01, 1, "",
                p => p.Noise.Mix,
                (p, v) => p with { Noise = p.Noise with { Mix = v } }),

            new("hp.on", "High-pass", "Filters", ControlKind.Toggle, 0, 1, 1, 1, "",
                p => p.HighPass.Enabled ? 1 : 0,
                (p, v) => p with { HighPass = p.HighPass with { Enabled = v > 0.5 } }),

            new("hp.freq", "High-pass corner", "Filters", ControlKind.Continuous,
                FilterParameters.MinFrequencyHz, FilterParameters.MaxFrequencyHz, 1,
                HighPassFilter.TransparentFrequencyHz, "Hz",
                p => p.HighPass.FrequencyHz,
                (p, v) => p with { HighPass = p.HighPass with { FrequencyHz = v } }),

            new("lp.on", "Low-pass", "Filters", ControlKind.Toggle, 0, 1, 1, 1, "",
                p => p.LowPass.Enabled ? 1 : 0,
                (p, v) => p with { LowPass = p.LowPass with { Enabled = v > 0.5 } }),

            new("lp.freq", "Low-pass corner", "Filters", ControlKind.Continuous,
                FilterParameters.MinFrequencyHz, FilterParameters.MaxFrequencyHz, 1,
                LowPassFilter.TransparentFrequencyHz, "Hz",
                p => p.LowPass.FrequencyHz,
                (p, v) => p with { LowPass = p.LowPass with { FrequencyHz = v } }),

            new("gate.on", "Gate", "Dynamics", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.Gate.Enabled ? 1 : 0,
                (p, v) => p with { Gate = p.Gate with { Enabled = v > 0.5 } }),

            new("gate.threshold", "Threshold", "Dynamics", ControlKind.Continuous, -80, 0, 0.5, -40, "dB",
                p => p.Gate.ThresholdDb,
                (p, v) => p with { Gate = p.Gate with { ThresholdDb = v } }),

            new("gate.hysteresis", "Hysteresis", "Dynamics", ControlKind.Continuous, 0, 24, 0.5, 3, "dB",
                p => p.Gate.HysteresisDb,
                (p, v) => p with { Gate = p.Gate with { HysteresisDb = v } }),

            new("gate.attack", "Attack", "Dynamics", ControlKind.Continuous, 0.01, 1000, 0.01, 5, "ms",
                p => p.Gate.AttackMs,
                (p, v) => p with { Gate = p.Gate with { AttackMs = v } }),

            new("gate.release", "Release", "Dynamics", ControlKind.Continuous, 0.01, 5000, 1, 100, "ms",
                p => p.Gate.ReleaseMs,
                (p, v) => p with { Gate = p.Gate with { ReleaseMs = v } }),

            new("gate.hold", "Hold", "Dynamics", ControlKind.Continuous, 0, 2000, 1, 50, "ms",
                p => p.Gate.HoldMs,
                (p, v) => p with { Gate = p.Gate with { HoldMs = v } }),

            new("gate.floor", "Floor", "Dynamics", ControlKind.Continuous, -120, 0, 1, -60, "dB",
                p => p.Gate.FloorDb,
                (p, v) => p with { Gate = p.Gate with { FloorDb = v } }),

            new("comp.on", "Compressor", "Dynamics", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.Compressor.Enabled ? 1 : 0,
                (p, v) => p with { Compressor = p.Compressor with { Enabled = v > 0.5 } }),

            new("comp.threshold", "Threshold", "Dynamics", ControlKind.Continuous, -60, 0, 0.5, -20, "dB",
                p => p.Compressor.ThresholdDb,
                (p, v) => p with { Compressor = p.Compressor with { ThresholdDb = v } }),

            new("comp.ratio", "Ratio", "Dynamics", ControlKind.Continuous, 1, 20, 0.1, 4, ":1",
                p => p.Compressor.Ratio,
                (p, v) => p with { Compressor = p.Compressor with { Ratio = v } }),

            new("comp.attack", "Attack", "Dynamics", ControlKind.Continuous, 0.01, 1000, 0.01, 10, "ms",
                p => p.Compressor.AttackMs,
                (p, v) => p with { Compressor = p.Compressor with { AttackMs = v } }),

            new("comp.release", "Release", "Dynamics", ControlKind.Continuous, 0.01, 5000, 1, 100, "ms",
                p => p.Compressor.ReleaseMs,
                (p, v) => p with { Compressor = p.Compressor with { ReleaseMs = v } }),

            new("comp.knee", "Knee", "Dynamics", ControlKind.Continuous, 0, 24, 0.5, 6, "dB",
                p => p.Compressor.KneeDb,
                (p, v) => p with { Compressor = p.Compressor with { KneeDb = v } }),

            new("comp.makeup", "Makeup", "Dynamics", ControlKind.Continuous, -12, 24, 0.5, 0, "dB",
                p => p.Compressor.MakeupDb,
                (p, v) => p with { Compressor = p.Compressor with { MakeupDb = v } }),

            new("deess.on", "De-esser", "DeEsser", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.DeEsser.Enabled ? 1 : 0,
                (p, v) => p with { DeEsser = p.DeEsser with { Enabled = v > 0.5 } }),

            new("deess.threshold", "Threshold", "DeEsser", ControlKind.Continuous, -60, 0, 0.5, -28, "dB",
                p => p.DeEsser.ThresholdDb,
                (p, v) => p with { DeEsser = p.DeEsser with { ThresholdDb = v } }),

            new("deess.amount", "Amount", "DeEsser", ControlKind.Continuous, 1, 20, 0.1, 4, ":1",
                p => p.DeEsser.Ratio,
                (p, v) => p with { DeEsser = p.DeEsser with { Ratio = v } }),

            new("deess.split", "Split", "DeEsser", ControlKind.Continuous, 1000, 20000, 10, 6000, "Hz",
                p => p.DeEsser.FrequencyHz,
                (p, v) => p with { DeEsser = p.DeEsser with { FrequencyHz = v } }),

            new("deess.attack", "Attack", "DeEsser", ControlKind.Continuous, 0.01, 1000, 0.01, 0.5, "ms",
                p => p.DeEsser.AttackMs,
                (p, v) => p with { DeEsser = p.DeEsser with { AttackMs = v } }),

            new("deess.release", "Release", "DeEsser", ControlKind.Continuous, 0.01, 5000, 0.1, 50, "ms",
                p => p.DeEsser.ReleaseMs,
                (p, v) => p with { DeEsser = p.DeEsser with { ReleaseMs = v } }),

            new("deess.maxred", "Depth", "DeEsser", ControlKind.Continuous, 0, 60, 0.5, 12, "dB",
                p => p.DeEsser.MaxReductionDb,
                (p, v) => p with { DeEsser = p.DeEsser with { MaxReductionDb = v } }),

            new("deess.sidechain.low", "Sidechain low", "DeEsser", ControlKind.Continuous, 20, 20000, 10, 4500, "Hz",
                p => p.DeEsser.SidechainLowHz,
                (p, v) => p with { DeEsser = p.DeEsser with { SidechainLowHz = v } }),

            new("deess.sidechain.high", "Sidechain high", "DeEsser", ControlKind.Continuous, 20, 24000, 10, 9000, "Hz",
                p => p.DeEsser.SidechainHighHz,
                (p, v) => p with { DeEsser = p.DeEsser with { SidechainHighHz = v } }),

            new("rev.on", "Reverb", "Reverb", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.Reverb.On ? 1 : 0,
                (p, v) => p with { Reverb = p.Reverb with { On = v > 0.5 } }),

            new("rev.size", "Size", "Reverb", ControlKind.Continuous,
                ReverbParameters.MinSize, ReverbParameters.MaxSize, 0.01,
                ReverbParameters.Neutral.Size, "",
                p => p.Reverb.Size,
                (p, v) => p with { Reverb = p.Reverb with { Size = v } }),

            new("rev.wet", "Wet", "Reverb", ControlKind.Continuous,
                ReverbParameters.MinWet, ReverbParameters.MaxWet, 0.01,
                ReverbParameters.Neutral.Wet, "",
                p => p.Reverb.Wet,
                (p, v) => p with { Reverb = p.Reverb with { Wet = v } }),

            new("pitch.on", "Pitch shift", "Pitch", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.PitchShift.On ? 1 : 0,
                (p, v) => p with { PitchShift = p.PitchShift with { On = v > 0.5 } }),

            new("pitch.semitones", "Semitones", "Pitch", ControlKind.Continuous,
                PitchShiftParameters.MinSemitones, PitchShiftParameters.MaxSemitones, 0.1,
                PitchShiftParameters.Neutral.Semitones, "",
                p => p.PitchShift.Semitones,
                (p, v) => p with { PitchShift = p.PitchShift with { Semitones = v } }),

            new("limiter.on", "Limiter", "Dynamics", ControlKind.Toggle, 0, 1, 1, 0, "",
                p => p.Limiter.Enabled ? 1 : 0,
                (p, v) => p with { Limiter = p.Limiter with { Enabled = v > 0.5 } }),

            new("limiter.ceiling", "Ceiling", "Dynamics", ControlKind.Continuous, -12, 0, 0.1, 0, "dB",
                p => p.Limiter.CeilingDb,
                (p, v) => p with { Limiter = p.Limiter with { CeilingDb = v } }),

            new("limiter.release", "Release", "Dynamics", ControlKind.Continuous, 1, 1000, 1, 50, "ms",
                p => p.Limiter.ReleaseMs,
                (p, v) => p with { Limiter = p.Limiter with { ReleaseMs = v } }),
        };

        // Ten ISO octave bands, indexed as TenBandEq expects: band0 is 31 Hz.
        for (int band = 0; band < 10; band++)
        {
            int index = band;
            double centre = TenBandEq.CentresHz[index];
            string label = centre >= 1000
                ? (centre / 1000).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " kHz"
                : centre.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " Hz";

            definitions.Add(new ParamDef(
                $"eq.band{index}", label, "EQ", ControlKind.Continuous,
                EqParameters.MinGainDb, EqParameters.MaxGainDb, 0.5, 0, "dB",
                p => p.Eq[index],
                (p, v) => p with { Eq = SetBand(p.Eq, index, v) }));
        }

        return definitions.ToArray();
    }

    private static EqParameters SetBand(EqParameters eq, int band, double gain) => band switch
    {
        0 => eq with { Gain31Db = gain },
        1 => eq with { Gain63Db = gain },
        2 => eq with { Gain125Db = gain },
        3 => eq with { Gain250Db = gain },
        4 => eq with { Gain500Db = gain },
        5 => eq with { Gain1kDb = gain },
        6 => eq with { Gain2kDb = gain },
        7 => eq with { Gain4kDb = gain },
        8 => eq with { Gain8kDb = gain },
        _ => eq with { Gain16kDb = gain },
    };
}
