namespace BetterRemoteDesktop;

internal static class H264RandomAccessSelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
        byte[] sps = [0, 0, 0, 1, 0x67, 0x42, 0x20], pps = [0, 0, 1, 0x68, 0x12];
        byte[] idr = [0, 0, 1, 0x65, 0x21], predicted = [0, 0, 0, 1, 0x41, 0x31];
        var tracker = new H264RandomAccess();
        Check(!tracker.Prepare(predicted).RandomAccess, "a dependent picture is never a catch-up point");
        Check(!tracker.Prepare(idr).RandomAccess, "an IDR without current parameter sets is not offered to a fresh decoder");
        byte[] complete = [.. sps, .. pps, .. idr];
        var first = tracker.Prepare(complete);
        Check(first.RandomAccess && ReferenceEquals(first.Data, complete), "complete Annex-B random-access units need no copy");
        var repeated = tracker.Prepare(idr);
        Check(repeated.RandomAccess && repeated.Data.SequenceEqual(complete), "a forced IDR receives its encoder generation's parameter sets");
        Check(ReferenceEquals(tracker.Prepare(predicted).Data, predicted), "ordinary dependent pictures are unchanged");
        tracker.Reset();
        Check(!tracker.Prepare(idr).RandomAccess, "encoder restart discards the previous generation's parameter sets");
        Check(!tracker.Prepare([.. sps, .. idr]).RandomAccess, "SPS alone does not establish a decodable access unit");
        Check(tracker.Prepare([.. pps, .. idr]).RandomAccess, "separate current-generation parameter sets are retained");
        Check(!tracker.Prepare([0, 0, 0, 4, 0x65, 1, 2, 3]).RandomAccess, "unsupported length-prefixed packets are not guessed");
        Check(!tracker.Prepare([0, 0, 1]).RandomAccess && !tracker.Prepare([0, 0, 1, 0x65]).RandomAccess,
            "truncated start codes and NAL headers are rejected");
        Check(!tracker.Prepare([0, 0, 1, 0xE5, 1]).RandomAccess, "forbidden NAL headers cannot become catch-up points");
        var huge = new byte[70 * 1024]; sps.CopyTo(huge, 0);
        tracker.Prepare(complete);
        Check(!tracker.Prepare([.. huge, .. pps, .. idr]).RandomAccess, "parameter-set memory is bounded");
        Check(!tracker.Prepare(idr).RandomAccess, "a rejected parameter update invalidates cached sets before the next IDR");
        Check(tracker.Prepare(complete).RandomAccess && tracker.Prepare(idr).RandomAccess,
            "fresh complete parameter sets restore random access after a rejected update");
        foreach (byte[] malformed in new byte[][] { [0, 0, 0, 4, 0x65, 1, 2, 3], [0, 0, 1], [0, 0, 1, 0xE5, 1] })
        {
            tracker.Prepare(complete);
            Check(!tracker.Prepare(malformed).RandomAccess && !tracker.Prepare(idr).RandomAccess,
                "unobserved updates in malformed or unsupported framing cannot reuse stale parameter sets");
        }
        // AMD H.264 MFT CBR trailing Filler Data (NAL type 12, 0x0C) regression check:
        byte[] filler = [0, 0, 0, 1, 0x0C, 0xFF, 0xFF, 0xFF, 0x80];
        byte[] withFiller = [.. predicted, .. filler];
        byte[] stripped = H264RandomAccess.StripFillerNals(withFiller);
        Check(stripped.SequenceEqual(predicted), "AMD CBR trailing H.264 Filler Data (NAL type 12) is stripped losslessly");
        byte[] idrWithFiller = [.. sps, .. pps, .. idr, .. filler];
        var preparedIdr = tracker.Prepare(idrWithFiller);
        Check(preparedIdr.RandomAccess && preparedIdr.Data.SequenceEqual(complete),
            "IDR access unit with trailing Filler Data preserves random access and strips filler bytes");
        Console.WriteLine($"Random-access packet checks passed: {checks}; synthetic NAL framing only.");
    }
}
