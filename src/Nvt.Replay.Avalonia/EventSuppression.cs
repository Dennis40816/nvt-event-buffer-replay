namespace Nvt.Replay.Avalonia;

// UI-thread only; each Enter token must be disposed once, normally by using.
internal sealed class EventSuppressionScope
{
    private int _depth;

    public bool IsActive => _depth > 0;

    public Scope Enter()
    {
        _depth++;
        return new Scope(this);
    }

    public readonly struct Scope : IDisposable
    {
        private readonly EventSuppressionScope _owner;

        internal Scope(EventSuppressionScope owner) => this._owner = owner;

        public void Dispose() => _owner._depth--;
    }
}
