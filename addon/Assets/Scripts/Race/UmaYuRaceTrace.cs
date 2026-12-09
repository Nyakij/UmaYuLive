using System;

/// <summary>
/// Playback buffer for one uma of the race field (Plan 1 Phase 4B): owns the 15 Hz samples Rust
/// streamed in `race_trace` and answers position, lane and speed at any race-clock time.
///
/// It never simulates: values between ticks are interpolated with a monotone cubic Hermite curve
/// (Fritsch-Carlson tangents), so a reader sees C1-smooth speed and lane curves instead of the
/// velocity corners a piecewise-linear read produced at every tick, and the curve cannot overshoot
/// the samples it joins. Endpoint samples stay exact, which keeps the gate hold and the finish
/// value identical to the trace. <see cref="UmaYuRaceField"/> converts the interpolated metres
/// through <see cref="UmaYuRaceTrack.PoseAt"/>, so the character follows the spline instead of a
/// straight world line. Sampling allocates nothing, which keeps the per-frame pose update free of
/// garbage collection.
/// </summary>
public sealed class UmaYuRaceTrace
{
    /// <summary>One skill activation as sent by the simulator (`start_m`/`end_m` in metres).</summary>
    public struct Skill
    {
        public int Id;
        public float StartM;
        public float EndM;
    }

    /// <summary>Zero-based field slot this trace belongs to.</summary>
    public int Slot { get; private set; }

    /// <summary>Number of samples in each array.</summary>
    public int Count { get; private set; }

    /// <summary>Tick duration in milliseconds (66.6667 for the simulator's 1/15 s step).</summary>
    public float DtMs { get; private set; }

    /// <summary>Distance along the course, in metres, non-decreasing.</summary>
    public float[] Pos { get; private set; }

    /// <summary>Displayed speed in metres per second.</summary>
    public float[] Speed { get; private set; }

    /// <summary>Lane offset in metres from the lane-0 reference.</summary>
    public float[] Lane { get; private set; }

    /// <summary>Remaining health points.</summary>
    public float[] Hp { get; private set; }

    /// <summary>Gate slot the race drew for this uma.</summary>
    public int GateLane { get; private set; }

    /// <summary>Delay between the start signal and this uma leaving the gate, in milliseconds.</summary>
    public float StartDelayMs { get; private set; }

    /// <summary>Simulated finish time, in seconds.</summary>
    public float FinishTimeSecs { get; private set; }

    /// <summary>Final ranking from the simulator; ties are already resolved by Rust.</summary>
    public int Order { get; private set; }

    /// <summary>Own skill activations, ordered by start distance.</summary>
    public Skill[] Skills { get; private set; } = Array.Empty<Skill>();

    private float[] _posTangent;
    private float[] _laneTangent;
    private float[] _speedTangent;

    /// <summary>Trace length in milliseconds, the clock total used by the controller.</summary>
    public float DurationMs => Count * DtMs;

    /// <summary>
    /// Installs the validated samples; the arrays are owned by this buffer afterwards. The Hermite
    /// tangents are derived here, once per trace, so a per-frame sample stays a handful of adds.
    /// </summary>
    public void Load(int slot, int count, float dtMs, float[] pos, float[] speed, float[] lane,
        float[] hp, int gateLane, float startDelayMs, float finishTimeSecs, int order,
        Skill[] skills)
    {
        Slot = slot;
        Count = count;
        DtMs = Math.Max(0.001f, dtMs);
        Pos = pos;
        Speed = speed;
        Lane = lane;
        Hp = hp;
        GateLane = gateLane;
        StartDelayMs = startDelayMs;
        FinishTimeSecs = finishTimeSecs;
        Order = order;
        Skills = skills ?? Array.Empty<Skill>();

        _posTangent = NewTangents(pos, count);
        _speedTangent = NewTangents(speed, count);
        _laneTangent = NewTangents(lane, count);
    }

    /// <summary>Interpolated position at <paramref name="posMs"/> along the race clock.</summary>
    public float SamplePos(float posMs)
    {
        if (Pos == null || Count == 0) return 0f;
        if (posMs <= 0f) return Pos[0];

        float tick = posMs / DtMs;
        int index = (int)tick;
        if (index >= Count - 1) return Pos[Count - 1];
        return Read(Pos, _posTangent, index, tick - index);
    }

    /// <summary>
    /// Interpolated position, lane and speed at <paramref name="posMs"/>. Returns false before a
    /// trace was installed, so the caller leaves the character on its gate pose. `lane` is metres
    /// from the lane-0 reference, exactly as the simulator recorded it.
    /// </summary>
    public bool TrySample(float posMs, out float pos, out float lane, out float speed)
    {
        pos = lane = speed = 0f;
        if (Pos == null || Count == 0) return false;
        if (posMs <= 0f)
        {
            pos = Pos[0];
            lane = Lane[0];
            speed = Speed[0];
            return true;
        }

        float tick = posMs / DtMs;
        int index = (int)tick;
        if (index >= Count - 1)
        {
            pos = Pos[Count - 1];
            lane = Lane[Count - 1];
            speed = Speed[Count - 1];
            return true;
        }

        float fraction = tick - index;
        pos = Read(Pos, _posTangent, index, fraction);
        lane = Read(Lane, _laneTangent, index, fraction);
        speed = Read(Speed, _speedTangent, index, fraction);
        return true;
    }

    private static float[] NewTangents(float[] values, int count)
    {
        if (values == null || count < 2) return null;
        var tangents = new float[count];
        BuildTangents(values, count, tangents);
        return tangents;
    }

    /// <summary>
    /// Fritsch-Carlson tangents for one channel. Samples are uniform in time (one per simulator
    /// tick), so a secant is just the difference between neighbours: a tangent at a local extremum
    /// is zeroed, and any interval whose end slopes would overshoot is scaled back onto the radius
    /// 3 circle. Both steps are what make the curve shape preserving, so a lane change eases
    /// sideways without ringing past the values the simulator recorded.
    /// </summary>
    private static void BuildTangents(float[] values, int count, float[] tangents)
    {
        tangents[0] = values[1] - values[0];
        tangents[count - 1] = values[count - 1] - values[count - 2];

        for (int index = 1; index < count - 1; index++)
        {
            float previous = values[index] - values[index - 1];
            float next = values[index + 1] - values[index];
            tangents[index] = previous * next <= 0f ? 0f : (previous + next) * 0.5f;
        }

        for (int index = 0; index < count - 1; index++)
        {
            float secant = values[index + 1] - values[index];
            if (secant == 0f)
            {
                tangents[index] = 0f;
                tangents[index + 1] = 0f;
                continue;
            }

            float first = tangents[index] / secant;
            float second = tangents[index + 1] / secant;
            float radius = first * first + second * second;
            if (radius <= 9f) continue;

            float scale = 3f / (float)Math.Sqrt(radius);
            tangents[index] = scale * first * secant;
            tangents[index + 1] = scale * second * secant;
        }
    }

    /// <summary>Cubic Hermite read of one interval; falls back to linear when no tangent exists.</summary>
    private static float Read(float[] values, float[] tangents, int index, float fraction)
    {
        if (tangents == null) return values[index] + (values[index + 1] - values[index]) * fraction;

        float squared = fraction * fraction;
        float cubed = squared * fraction;
        return (2f * cubed - 3f * squared + 1f) * values[index]
            + (cubed - 2f * squared + fraction) * tangents[index]
            + (-2f * cubed + 3f * squared) * values[index + 1]
            + (cubed - squared) * tangents[index + 1];
    }
}
