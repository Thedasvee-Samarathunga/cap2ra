using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows.Input;

namespace Captura.Models
{
    public class FFmpegLogItem : NotifyPropertyChanged
    {
        // UI is refreshed at most this often, no matter how fast FFmpeg writes
        const int UiRefreshMs = 250;

        // Keep the on-screen log bounded; the full log is still available via Copy
        const int MaxDisplayChars = 200000;

        // Last few non-progress lines, used to explain failures
        const int RecentLineCount = 6;

        public string Name { get; }

        readonly object _lock = new object();
        readonly StringBuilder _complete = new StringBuilder();
        readonly StringBuilder _display = new StringBuilder();
        readonly Queue<string> _recent = new Queue<string>();
        readonly Timer _timer;

        string _content = "", _frame = "";
        string _pendingFrame;
        bool _contentDirty;

        public FFmpegLogItem(string Name, IClipboardService ClipboardService)
        {
            this.Name = Name;

            CopyToClipboardCommand = new DelegateCommand(() =>
            {
                string text;

                lock (_lock)
                    text = _complete.ToString();

                ClipboardService.SetText(text);
            });

            RemoveCommand = new DelegateCommand(() =>
            {
                _timer.Dispose();
                RemoveRequested?.Invoke();
            });

            _timer = new Timer(_ => Flush(), null, UiRefreshMs, UiRefreshMs);
        }

        // Appends are buffered and pushed to the UI on a timer instead of on every FFmpeg line.
        public void Write(string Text)
        {
            if (Text == null)
            {
                // End of stream: final flush, stop timer
                Flush();
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            lock (_lock)
            {
                _complete.AppendLine(Text);

                if (Text.StartsWith("frame=") || Text.StartsWith("size="))
                {
                    _pendingFrame = Text;
                }
                else
                {
                    _display.AppendLine(Text);

                    if (_display.Length > MaxDisplayChars)
                        _display.Remove(0, _display.Length - MaxDisplayChars);

                    _contentDirty = true;

                    if (!string.IsNullOrWhiteSpace(Text) && !Text.StartsWith("> "))
                    {
                        _recent.Enqueue(Text.Trim());

                        while (_recent.Count > RecentLineCount)
                            _recent.Dequeue();
                    }
                }
            }
        }

        /// <summary>
        /// Returns the last few FFmpeg messages (usually the actual error).
        /// </summary>
        public string GetRecentErrors()
        {
            lock (_lock)
            {
                return string.Join(Environment.NewLine, _recent.ToArray());
            }
        }

        void Flush()
        {
            string frame = null, content = null;

            lock (_lock)
            {
                if (_pendingFrame != null)
                {
                    frame = _pendingFrame;
                    _pendingFrame = null;
                }

                if (_contentDirty)
                {
                    content = _display.ToString();
                    _contentDirty = false;
                }
            }

            if (frame != null)
                Frame = frame;

            if (content != null)
                Content = content;
        }

        public string Frame
        {
            get => _frame;
            private set
            {
                _frame = value;

                OnPropertyChanged();
            }
        }

        public string Content
        {
            get => _content;
            private set
            {
                _content = value;

                OnPropertyChanged();
            }
        }

        public ICommand CopyToClipboardCommand { get; }

        public ICommand RemoveCommand { get; }

        public event Action RemoveRequested;
    }
}
