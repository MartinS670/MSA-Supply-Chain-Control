using System;

namespace Cargo3.Briar;

internal readonly struct StockRetrySchedule
{
    internal const uint InitialInterval = 1024;
    internal const uint MaximumInterval = 4096;
    private const uint InitialSetupWindow = 32;

    internal readonly uint Frame;
    internal readonly uint Interval;
    internal readonly (int SignedAmount, long Stock, long Incoming, long Outgoing) Inputs;
    internal readonly (int SignedAmount, long Stock, long Incoming, long Outgoing) Estimate;
    private readonly uint probeFrame;

    private StockRetrySchedule(uint frame, uint interval,
        (int SignedAmount, long Stock, long Incoming, long Outgoing) inputs,
        (int SignedAmount, long Stock, long Incoming, long Outgoing) estimate, uint probeFrame)
    {
        Frame = frame;
        Interval = interval;
        Inputs = inputs;
        Estimate = estimate;
        this.probeFrame = probeFrame;
    }

    internal StockRetrySchedule Reject(uint frame,
        (int SignedAmount, long Stock, long Incoming, long Outgoing) inputs,
        (int SignedAmount, long Stock, long Incoming, long Outgoing) estimate) =>
        new(frame, Interval != 0 && Inputs == inputs && Estimate == estimate
            ? Math.Min(MaximumInterval, Interval * 2) : InitialInterval, inputs, estimate, frame);

    internal bool Defers(uint frame) => unchecked(frame - Frame) < Interval;
    internal bool WaitsForProbe(uint frame,
        (int SignedAmount, long Stock, long Incoming, long Outgoing) estimate) =>
        Interval > InitialInterval && Defers(frame) && Estimate == estimate &&
        unchecked(frame - probeFrame) < InitialInterval;

    internal StockRetrySchedule Probed(uint frame) => new(Frame, Interval, Inputs, Estimate, frame);
    internal uint Due => unchecked(Frame + Interval);

    // Recorded forwarding arrived 10–13 frames after creation. Accept a
    // generous first wave; never attribute substantially later reuse of the
    // same entity, resource and signed quantity to this submission.
    internal static bool MatchesFirstSetup(uint frame, uint submitted, int requested, int observedAmount,
        bool alreadyObserved) => !alreadyObserved && requested != 0 && requested == observedAmount &&
        unchecked(frame - submitted) <= InitialSetupWindow;
}
