using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RtspAudioClockHistoryTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private const ulong Epoch = 1_700_000_000_000;

    private static string[] Rows(RtspAudioClockHistory history) =>
        history.Describe().Split(" history=")[1].Split(';');

    [Fact]
    public void KeepsOnlyLast64ObservationsInChronologicalOrder()
    {
        var history = new RtspAudioClockHistory();
        for (int i = 0; i < 72; i++)
            history.Add(Epoch + (ulong)(i * 20), i * 20 * Ms, (uint)(300 + i),
                (300 + i) * 1250L, 0, 0, true, CameraClockReason.None, -Ms, 2 * Ms);

        Assert.Equal(64, history.Count);
        Assert.StartsWith("count=64 columns=", history.Describe());
        string[] rows = Rows(history);
        Assert.Equal(64, rows.Length);
        Assert.Equal(Enumerable.Range(308, 64), rows.Select(row => int.Parse(row.Split(',')[0])));
        Assert.Equal("308,38.5,20,20,0,0,camera,None,-1,2", rows[0]);
        Assert.Equal("371,46.375,20,20,0,0,camera,None,-1,2", rows[^1]);
        Assert.DoesNotContain(Epoch.ToString(), history.Describe());
    }

    [Fact]
    public void UnknownZeroOutOfRangeAndBackwardTimestampsAreNotFabricated()
    {
        var history = new RtspAudioClockHistory();
        void Add(ulong? source, long receipt) =>
            history.Add(source, receipt * Ms, 505, 631250, 0, null,
                false, CameraClockReason.None, -2 * Ms, null);

        Add(Epoch, 0);
        Add(Epoch - 2, 1);
        Add(0, 2);
        Add(null, 3);
        Add(Epoch, 4);
        Add(ulong.MaxValue, 5);
        var rows = Rows(history);
        Assert.Equal("505,63.125,na,na,0,na,receipt,None,-2,na", rows[0]);
        Assert.Equal("505,63.125,-2,1,0,na,receipt,None,-2,na", rows[1]);
        for (int i = 2; i < rows.Length; i++)
            Assert.Equal("505,63.125,na,1,0,na,receipt,None,-2,na", rows[i]);
        Assert.DoesNotContain(ulong.MaxValue.ToString(), history.Describe());

        history.Clear();
        Assert.Equal(0, history.Count);
        Add(Epoch + 100, 100);
        Assert.Equal("505,63.125,na,na,0,na,receipt,None,-2,na", Assert.Single(Rows(history)));
    }
}
