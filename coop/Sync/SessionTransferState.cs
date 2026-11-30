using System;

namespace RatopiaCoop.Sync
{
    public enum TransferPhase { Idle, AwaitingSnapshot, Sending, Receiving, Loading, AwaitingReady, Playing, Failed }

    /// <summary>Unity-independent transfer identity/deadline gate, also used by recovery tests.</summary>
    public sealed class SessionTransferState
    {
        public TransferPhase Phase { get; private set; }
        public string Id { get; private set; } = string.Empty;
        public int Generation { get; private set; }
        private double _deadline;

        public void Begin(string id, TransferPhase phase, double now, double timeout)
        {
            Generation++;
            Id = id; Phase = phase; _deadline = now + timeout;
        }
        public void Move(TransferPhase phase, double now, double timeout)
        {
            Phase = phase; _deadline = now + timeout;
        }
        public bool Matches(string id, TransferPhase phase) => Id == id && Phase == phase;
        public bool Expired(double now) => Phase != TransferPhase.Idle && Phase != TransferPhase.Playing &&
            Phase != TransferPhase.Failed && now >= _deadline;
        public void End(bool failed = false)
        {
            Generation++; Id = string.Empty; Phase = failed ? TransferPhase.Failed : TransferPhase.Idle;
        }
    }
}
