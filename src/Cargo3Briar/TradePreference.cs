using System;

namespace Cargo3.Briar;

internal static class TradePreference
{
    internal const int LegacyImmediateFallback = 6;
    internal const int FramesPerDay = 262144;
    private const int PriorityLevels = 5;
    private const int FallbackRank = 2 * PriorityLevels;

    internal static int Mode(int savedMode, bool hasChoices) =>
        savedMode == 0 && hasChoices ? LegacyImmediateFallback : savedMode;

    internal static int Rank(int mode, int partnerPriority, int districtPriority, bool hasChoices, bool waiting)
    {
        if (mode == 0)
            return 0;
        if (mode == 4)
            return -1;

        int partnerRank = partnerPriority == 0 ? int.MaxValue : partnerPriority - 1;
        int districtRank = districtPriority == 0 ? int.MaxValue : PriorityLevels + districtPriority - 1;
        int rank = mode switch
        {
            2 => partnerRank,
            3 => districtRank,
            _ => Math.Min(partnerRank, districtRank)
        };
        if (rank != int.MaxValue)
            return rank;
        if (mode is 1 or 2 or 3 || mode == 5 && hasChoices && waiting)
            return -1;
        return hasChoices ? FallbackRank : 0;
    }

    // The initiator ranks its candidates. Counterparty policies determine
    // eligibility, including the temporary wait before accepting reserve choices.
    internal static int RouteRank(int initiator, int counterparty) =>
        counterparty < 0 ? -1 : initiator;

    internal static bool IsWaiting(uint currentFrame, uint startFrame, int waitMinutes, int framesPerDay)
    {
        return unchecked(currentFrame - startFrame) < WaitFrames(waitMinutes, framesPerDay);
    }

    internal static long WaitFrames(int minutes, int framesPerDay = FramesPerDay) =>
        minutes <= 0 || framesPerDay <= 0 ? 0 : ((long)minutes * framesPerDay + 1439) / 1440;
}
