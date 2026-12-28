using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SubmitServ.Services
{
    /// <summary>
    /// Keeps ETA submissions at or below a maximum number of receipts in any one second: a request waits until the
    /// receipts sent during the last second plus its own fit under the cap. The rate is read on every call, so a new
    /// value in Config applies immediately.
    /// </summary>
    public sealed class RateLimiter
    {
        private readonly Func<int> _perSecond;
        private readonly Queue<(DateTime Time, int Receipts)> _sent = new Queue<(DateTime, int)>();

        public RateLimiter(Func<int> perSecond)
        {
            _perSecond = perSecond;
        }

        /// <summary>Waits for the turn of a request with <paramref name="receipts"/> receipts. False when stopping.</summary>
        public async Task<bool> WaitAsync(int receipts, Func<bool> isStopping)
        {
            while (!isStopping())
            {
                lock (_sent)
                {
                    var now = DateTime.UtcNow;
                    while (_sent.Count > 0 && now - _sent.Peek().Time >= TimeSpan.FromSeconds(1)) _sent.Dequeue();

                    // An empty window always lets the request go (the cap may have been lowered below its size).
                    if (_sent.Count == 0 || _sent.Sum(x => x.Receipts) + receipts <= _perSecond())
                    {
                        _sent.Enqueue((now, receipts));
                        return true;
                    }
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
            return false;
        }
    }
}
