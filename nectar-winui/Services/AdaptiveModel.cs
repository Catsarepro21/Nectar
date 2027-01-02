namespace Nectar.WinUI.Services;

/// <summary>
/// Coarse user activity classes. Direct C# port of adaptive-engine:src-tauri/src/adaptive_model.rs.
/// </summary>
public enum AdaptiveActivity
{
    Idle = 0,
    Study = 1,
    Development = 2,
    Gaming = 3,
    Creative = 4,
    Media = 5,
    General = 6
}

/// <summary>
/// Seven coarse nullable feature bins (0..7):
/// [0] app category, [1] CPU band, [2] GPU band, [3] fullscreen flag,
/// [4] idle band, [5] media playing flag, [6] time-of-day bucket.
/// Never stores window titles, URLs, text, or raw process paths.
/// </summary>
public readonly struct AdaptiveContext
{
    public const int FeatureCount = 7;

    public byte? AppCategory { get; }
    public byte? CpuBand { get; }
    public byte? GpuBand { get; }
    public byte? FullscreenFlag { get; }
    public byte? IdleBand { get; }
    public byte? MediaPlayingFlag { get; }
    public byte? TimeOfDayBucket { get; }

    public AdaptiveContext(
        byte? appCategory,
        byte? cpuBand,
        byte? gpuBand,
        byte? fullscreenFlag,
        byte? idleBand,
        byte? mediaPlayingFlag,
        byte? timeOfDayBucket)
    {
        AppCategory = appCategory;
        CpuBand = cpuBand;
        GpuBand = gpuBand;
        FullscreenFlag = fullscreenFlag;
        IdleBand = idleBand;
        MediaPlayingFlag = mediaPlayingFlag;
        TimeOfDayBucket = timeOfDayBucket;
    }

    public AdaptiveContext(byte?[] bins)
    {
        if (bins is null || bins.Length != FeatureCount)
        {
            throw new ArgumentException($"AdaptiveContext requires exactly {FeatureCount} feature bins.", nameof(bins));
        }

        AppCategory = bins[0];
        CpuBand = bins[1];
        GpuBand = bins[2];
        FullscreenFlag = bins[3];
        IdleBand = bins[4];
        MediaPlayingFlag = bins[5];
        TimeOfDayBucket = bins[6];
    }

    public byte? this[int index] => index switch
    {
        0 => AppCategory,
        1 => CpuBand,
        2 => GpuBand,
        3 => FullscreenFlag,
        4 => IdleBand,
        5 => MediaPlayingFlag,
        6 => TimeOfDayBucket,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };
}

public readonly record struct AdaptiveSuggestion(AdaptiveActivity Activity, double Confidence);

public sealed class AdaptiveModelState
{
    public uint[] Classes { get; set; } = new uint[AdaptiveModel.ActivityCount];
    public uint[] CountsFlat { get; set; } = new uint[AdaptiveModel.ActivityCount * AdaptiveModel.FeatureCount * AdaptiveModel.BinCount];
    public uint[] TransitionsFlat { get; set; } = new uint[AdaptiveModel.ActivityCount * AdaptiveModel.ActivityCount];
}

/// <summary>
/// Small, bounded smoothed categorical Naive Bayes classifier + 7x7 Markov transition table.
/// No OS hooks, disk I/O, or hardware control. Only explicit user confirmations call Learn().
/// </summary>
public sealed class AdaptiveModel
{
    public const int ActivityCount = 7;
    public const int FeatureCount = 7;
    public const int BinCount = 8;
    public const uint MaxClassSamples = 4096;
    public const double ConfidenceThreshold = 0.80;

    private static readonly AdaptiveActivity[] AllActivities =
    [
        AdaptiveActivity.Idle,
        AdaptiveActivity.Study,
        AdaptiveActivity.Development,
        AdaptiveActivity.Gaming,
        AdaptiveActivity.Creative,
        AdaptiveActivity.Media,
        AdaptiveActivity.General
    ];

    private readonly uint[] _classes = new uint[ActivityCount];
    private readonly uint[,,] _counts = new uint[ActivityCount, FeatureCount, BinCount];
    private readonly uint[,] _transitions = new uint[ActivityCount, ActivityCount];

    public uint TotalSamples
    {
        get
        {
            uint sum = 0;
            for (int c = 0; c < ActivityCount; c++) sum += _classes[c];
            return sum;
        }
    }

    public uint GetClassSampleCount(AdaptiveActivity activity) => _classes[(int)activity];

    public int ApproximateTableBytes =>
        (ActivityCount + ActivityCount * FeatureCount * BinCount + ActivityCount * ActivityCount) * sizeof(uint);

    public void Learn(AdaptiveContext context, AdaptiveActivity label)
    {
        int c = (int)label;
        if (_classes[c] >= MaxClassSamples)
        {
            _classes[c] /= 2;
            for (int f = 0; f < FeatureCount; f++)
            {
                for (int b = 0; b < BinCount; b++)
                {
                    _counts[c, f, b] /= 2;
                }
            }
        }

        _classes[c] += 1;
        for (int f = 0; f < FeatureCount; f++)
        {
            byte? bin = context[f];
            if (bin.HasValue && bin.Value < BinCount)
            {
                _counts[c, f, bin.Value] += 1;
            }
        }
    }

    /// <summary>
    /// Smoothed categorical Naive Bayes. Abstains on sparse, cold-start, or ambiguous data.
    /// Confidence is a normalized model score, not a calibrated probability.
    /// </summary>
    public AdaptiveSuggestion? Predict(AdaptiveContext context)
    {
        int validFeatures = 0;
        for (int f = 0; f < FeatureCount; f++)
        {
            byte? bin = context[f];
            if (bin.HasValue && bin.Value < BinCount)
            {
                validFeatures++;
            }
        }

        if (validFeatures < 2)
        {
            return null;
        }

        uint total = 0;
        int readyClasses = 0;
        for (int c = 0; c < ActivityCount; c++)
        {
            total += _classes[c];
            if (_classes[c] >= 4) readyClasses++;
        }

        if (total < 16 || readyClasses < 2)
        {
            return null;
        }

        Span<double> scores = stackalloc double[ActivityCount];
        int best = -1;
        double bestScore = double.NegativeInfinity;

        for (int c = 0; c < ActivityCount; c++)
        {
            if (_classes[c] < 4)
            {
                scores[c] = double.NegativeInfinity;
                continue;
            }

            double score = Math.Log((_classes[c] + 1.0) / (total + (double)ActivityCount));
            for (int f = 0; f < FeatureCount; f++)
            {
                byte? bin = context[f];
                if (bin.HasValue && bin.Value < BinCount)
                {
                    uint observed = 0;
                    for (int b = 0; b < BinCount; b++)
                    {
                        observed += _counts[c, f, b];
                    }

                    score += Math.Log((_counts[c, f, bin.Value] + 1.0) / (observed + (double)BinCount));
                }
            }

            scores[c] = score;
            if (best < 0 || score > bestScore)
            {
                best = c;
                bestScore = score;
            }
        }

        if (best < 0 || double.IsNegativeInfinity(bestScore))
        {
            return null;
        }

        double norm = 0.0;
        for (int c = 0; c < ActivityCount; c++)
        {
            if (!double.IsNegativeInfinity(scores[c]))
            {
                norm += Math.Exp(scores[c] - bestScore);
            }
        }

        double confidence = 1.0 / norm;
        return confidence >= ConfidenceThreshold
            ? new AdaptiveSuggestion(AllActivities[best], confidence)
            : null;
    }

    /// <summary>
    /// Learn transitions between confirmed activities, never raw application history.
    /// </summary>
    public void LearnTransition(AdaptiveActivity from, AdaptiveActivity to)
    {
        if (from == to) return;

        int r = (int)from;
        uint sum = 0;
        for (int c = 0; c < ActivityCount; c++) sum += _transitions[r, c];

        if (sum >= MaxClassSamples)
        {
            for (int c = 0; c < ActivityCount; c++) _transitions[r, c] /= 2;
        }

        _transitions[r, (int)to] += 1;
    }

    /// <summary>
    /// Strictly for UI preselection only; never predictive hardware actuation.
    /// </summary>
    public AdaptiveSuggestion? PredictNext(AdaptiveActivity from)
    {
        int r = (int)from;
        uint total = 0;
        int best = 0;
        uint bestCount = 0;
        for (int c = 0; c < ActivityCount; c++)
        {
            uint val = _transitions[r, c];
            total += val;
            if (c == 0 || val > bestCount)
            {
                best = c;
                bestCount = val;
            }
        }

        if (total < 8) return null;

        double confidence = (double)bestCount / total;
        return confidence >= ConfidenceThreshold
            ? new AdaptiveSuggestion(AllActivities[best], confidence)
            : null;
    }

    public void Reset()
    {
        Array.Clear(_classes, 0, _classes.Length);
        Array.Clear(_counts, 0, _counts.Length);
        Array.Clear(_transitions, 0, _transitions.Length);
    }

    public AdaptiveModelState ExportState()
    {
        var state = new AdaptiveModelState();
        Array.Copy(_classes, state.Classes, ActivityCount);

        int idx = 0;
        for (int c = 0; c < ActivityCount; c++)
            for (int f = 0; f < FeatureCount; f++)
                for (int b = 0; b < BinCount; b++)
                    state.CountsFlat[idx++] = _counts[c, f, b];

        idx = 0;
        for (int r = 0; r < ActivityCount; r++)
            for (int c = 0; c < ActivityCount; c++)
                state.TransitionsFlat[idx++] = _transitions[r, c];

        return state;
    }

    public void ImportState(AdaptiveModelState? state)
    {
        Reset();
        if (state is null) return;

        if (state.Classes is { Length: ActivityCount })
        {
            for (int c = 0; c < ActivityCount; c++)
                _classes[c] = Math.Min(state.Classes[c], MaxClassSamples);
        }

        if (state.CountsFlat is { Length: ActivityCount * FeatureCount * BinCount })
        {
            int idx = 0;
            for (int c = 0; c < ActivityCount; c++)
                for (int f = 0; f < FeatureCount; f++)
                    for (int b = 0; b < BinCount; b++)
                        _counts[c, f, b] = Math.Min(state.CountsFlat[idx++], MaxClassSamples);
        }

        if (state.TransitionsFlat is { Length: ActivityCount * ActivityCount })
        {
            int idx = 0;
            for (int r = 0; r < ActivityCount; r++)
                for (int c = 0; c < ActivityCount; c++)
                    _transitions[r, c] = Math.Min(state.TransitionsFlat[idx++], MaxClassSamples);
        }
    }
}
