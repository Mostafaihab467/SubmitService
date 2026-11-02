using Avalonia.Threading;
using System;
using System.Collections.Generic;

namespace submitServWinCASH.Services
{
    /// <summary>
    /// Log buffer for one worker. It has two parts that are rendered together:
    ///  - "events": persistent, timestamped lines (start/stop, e-mail alert results/failures);
    ///  - "cycle": the per-cycle text that is replaced at the start of every cycle (original behaviour).
    /// All calls may come from any thread; rendering happens on the UI thread.
    /// </summary>
    public sealed class WorkerLog
    {
        private const int MaxEventLines = 40;

        private readonly object _lock = new object();
        private readonly List<string> _events = new List<string>();
        private string _cycle = string.Empty;
        private readonly Action<string> _render;

        /// <param name="render">Called on the UI thread with the full text to display.</param>
        public WorkerLog(Action<string> render)
        {
            _render = render;
        }

        public void Cycle(string text, bool replace)
        {
            lock (_lock)
            {
                _cycle = replace ? text : _cycle + text;
            }
            Render();
        }

        public void Event(string text)
        {
            lock (_lock)
            {
                _events.Add($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text.Trim()}");
                if (_events.Count > MaxEventLines) _events.RemoveAt(0);
            }
            Render();
        }

        public void Clear()
        {
            lock (_lock)
            {
                _events.Clear();
                _cycle = string.Empty;
            }
            Render();
        }

        private void Render()
        {
            string text;
            lock (_lock)
            {
                text = _events.Count == 0
                    ? _cycle
                    : string.Join("\n", _events) + (_cycle.Length > 0 ? "\n-----\n" + _cycle : string.Empty);
            }

            if (Dispatcher.UIThread.CheckAccess()) _render(text);
            else Dispatcher.UIThread.Post(() => _render(text));
        }
    }
}
