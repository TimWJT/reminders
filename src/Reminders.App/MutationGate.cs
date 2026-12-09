namespace Reminders.App;

/// <summary>
/// Keeps a refresh from showing what it read while this app's own change (tick off, edit, delete) was
/// still on its way to the server: that data can be stale and bring a ticked-off reminder back.
/// </summary>
internal sealed class MutationGate
{
    public enum Verdict { Show, ReadAgain, Wait }

    private int _inFlight;
    private bool _refreshWaiting;

    /// <summary>Goes up when a change starts and again when it ends.</summary>
    public long Version { get; private set; }
    public bool Busy => _inFlight > 0;

    public void Begin() { _inFlight++; Version++; }

    /// <summary>Ends a change. True when a refresh was held back for it and should run now.</summary>
    public bool End()
    {
        _inFlight--;
        Version++;
        if (_inFlight > 0 || !_refreshWaiting) return false;
        _refreshWaiting = false;
        return true;
    }

    /// <summary>
    /// After a refresh has read the sources (it read <paramref name="versionBefore"/> first): show it,
    /// read again (a change started and finished meanwhile), or wait for the change in flight to end.
    /// </summary>
    public Verdict AfterRead(long versionBefore)
    {
        if (_inFlight > 0) { _refreshWaiting = true; return Verdict.Wait; }
        return Version != versionBefore ? Verdict.ReadAgain : Verdict.Show;
    }
}
