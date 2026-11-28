using System;
using System.Collections.Generic;
using System.Linq;

namespace SeewoAutoLogin
{
    /// <summary>Request-driven account group rotation shared by both hosts.</summary>
    public sealed class SeewoUserListRotationService : IDisposable
    {
        private static readonly TimeSpan SameSessionWindow = TimeSpan.FromSeconds(10);
        private readonly object _sync = new object();
        private DateTimeOffset? _firstRequestAt;
        private int _groupIndex;
        private int _totalRequests;
        public event Action<int, bool> RotationChanged;
        public int CurrentGroupIndex { get { lock (_sync) return _groupIndex; } }
        public int TotalRequests { get { lock (_sync) return _totalRequests; } }
        public DateTimeOffset? LastRotationAt { get; private set; }

        public IReadOnlyList<SeewoAccount> SelectAccountsForRequest(IReadOnlyList<SeewoAccount> allAccounts, out int groupIndex, int configuredGroupSize = 6)
        {
            var snapshot = (allAccounts ?? Array.Empty<SeewoAccount>()).Where(a => a != null && !string.IsNullOrWhiteSpace(a.Username)).ToList();
            groupIndex = 0;
            if (snapshot.Count == 0) return snapshot;
            var groupSize = NormalizeGroupSize(configuredGroupSize);
            if (snapshot.Count <= groupSize) { RecordGroupIndex(0); return snapshot; }
            int next;
            bool withinWindow;
            lock (_sync)
            {
                _totalRequests++;
                withinWindow = _firstRequestAt.HasValue && DateTimeOffset.UtcNow - _firstRequestAt.Value <= SameSessionWindow;
                next = withinWindow ? (_groupIndex + 1) % (int)Math.Ceiling(snapshot.Count / (double)groupSize) : 0;
                _groupIndex = next;
                _firstRequestAt = DateTimeOffset.UtcNow;
            }
            LastRotationAt = DateTimeOffset.UtcNow;
            groupIndex = next;
            RotationChanged?.Invoke(next, withinWindow && next != 0);
            return snapshot.Skip(next * groupSize).Take(groupSize).ToList();
        }

        public static int NormalizeGroupSize(int groupSize) => groupSize == 4 ? 4 : 6;
        private void RecordGroupIndex(int index)
        {
            lock (_sync) { _groupIndex = index; _firstRequestAt = DateTimeOffset.UtcNow; _totalRequests++; }
            LastRotationAt = DateTimeOffset.UtcNow;
            RotationChanged?.Invoke(index, false);
        }
        public void Dispose() { }
    }
}