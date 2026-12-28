using System;
using System.Collections.Generic;
using System.Linq;

namespace Ice {
    public sealed class NotificationItem {
        public string Id;
        public string DedupeKey;
        public string TargetKind;
        public string TargetId;
        public string Title;
        public string Detail;
        public Action OnClick;
        public DateTime CreatedAt;
        public bool Clicked;
    }

    public interface INotificationPresenter {
        void ShowBalloon(int timeoutMs, string title, string detail);
    }

    /// <summary>
    /// Sequential, target-isolated notification dispatcher with bounded timeout-attribution tracking.
    /// - Retains timed-out balloon attribution across brief idle gaps (up to MaxUnackedRetention),
    ///   so late anonymous OS close/click callbacks for a timed-out balloon A never skip or misroute
    ///   to a newly queued balloon B even if the queue was briefly empty when A timed out.
    /// - Expires stale unacknowledged timeouts after MaxUnackedRetention so Do-Not-Disturb swallowed
    ///   balloons never permanently block normal direct clicks.
    /// - Supports explicit ID-addressed click/close callbacks as well as dynamic privacy/silence redaction.
    /// </summary>
    public sealed class NotificationManager {
        private const int MaxHistory = 24;
        private static readonly TimeSpan MaxUnackedRetention = TimeSpan.FromSeconds(30);

        private readonly object _sync = new object();
        private readonly IClock _clock;
        private readonly INotificationPresenter _presenter;
        private readonly TimeSpan _displayTimeout;

        private readonly Queue<NotificationItem> _queue = new Queue<NotificationItem>();
        private readonly List<NotificationItem> _history = new List<NotificationItem>();
        private readonly Dictionary<string, DateTime> _dedupeSeen = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, NotificationItem> _byId = new Dictionary<string, NotificationItem>(StringComparer.Ordinal);
        // Timestamps of locally timed-out OS balloons that have not yet received an OS close/click callback.
        private readonly Queue<DateTime> _unackedTimeouts = new Queue<DateTime>();

        private NotificationItem _active;
        private DateTime _activeShownAt = DateTime.MinValue;
        private long _idSeq;

        public Func<bool> IsSilencedProvider;
        public Func<NotificationItem, string> DetailRedactor;
        public Action FallbackClickAction;

        public NotificationManager(INotificationPresenter presenter, IClock clock = null, int displayTimeoutMs = 7500) {
            _presenter = presenter;
            _clock = clock ?? SystemClock.Instance;
            _displayTimeout = TimeSpan.FromMilliseconds(Math.Max(1000, displayTimeoutMs));
        }

        public NotificationItem Active {
            get { lock (_sync) { return _active; } }
        }

        public int QueuedCount {
            get { lock (_sync) { return _queue.Count; } }
        }

        public int DedupeCount {
            get { lock (_sync) { return _dedupeSeen.Count; } }
        }

        public int UnackedTimedOutCount {
            get {
                lock (_sync) {
                    PruneExpiredTimeoutsLocked(_clock.Now);
                    return _unackedTimeouts.Count;
                }
            }
        }

        public List<NotificationItem> GetRecentHistory() {
            lock (_sync) {
                return _history.ToList();
            }
        }

        private bool IsCurrentlySilenced() {
            Func<bool> fn = IsSilencedProvider;
            if (fn == null) return false;
            try { return fn(); } catch { return false; }
        }

        private void ApplyRedaction(NotificationItem item) {
            if (item == null) return;
            Func<NotificationItem, string> redactor = DetailRedactor;
            if (redactor == null) return;
            try {
                item.Detail = redactor(item) ?? "";
            } catch { }
        }

        private void PruneExpiredTimeoutsLocked(DateTime now) {
            while (_unackedTimeouts.Count > 0) {
                DateTime ts = _unackedTimeouts.Peek();
                if (now - ts >= MaxUnackedRetention || now < ts) {
                    _unackedTimeouts.Dequeue();
                } else {
                    break;
                }
            }
        }

        public void ClearPendingAndActive() {
            lock (_sync) {
                _queue.Clear();
                _active = null;
                _unackedTimeouts.Clear();
            }
        }

        public void RedactQueuedDetails(Func<NotificationItem, string> redactor) {
            if (redactor == null) return;
            lock (_sync) {
                if (_active != null) {
                    _active.Detail = redactor(_active) ?? "";
                }
                foreach (NotificationItem item in _queue) {
                    item.Detail = redactor(item) ?? "";
                }
            }
        }

        public bool Enqueue(
            string title,
            string detail,
            string targetKind,
            string targetId,
            Action onClick,
            string dedupeKey = null,
            bool silenced = false) {

            bool effectiveSilenced = silenced || IsCurrentlySilenced();
            NotificationItem toShowNow = null;

            lock (_sync) {
                DateTime now = _clock.Now;
                PruneDedupeLocked(now);
                PruneExpiredTimeoutsLocked(now);

                if (!string.IsNullOrEmpty(dedupeKey)) {
                    if (_dedupeSeen.ContainsKey(dedupeKey)) return false;
                    _dedupeSeen[dedupeKey] = now;
                }

                var item = new NotificationItem {
                    Id = "N" + (++_idSeq),
                    DedupeKey = dedupeKey ?? "",
                    TargetKind = targetKind ?? "",
                    TargetId = targetId ?? "",
                    Title = title ?? "",
                    Detail = detail ?? "",
                    OnClick = onClick,
                    CreatedAt = now
                };
                ApplyRedaction(item);

                if (effectiveSilenced) {
                    return false;
                }

                _history.Insert(0, item);
                _byId[item.Id] = item;
                if (_history.Count > MaxHistory) {
                    for (int i = MaxHistory; i < _history.Count; i++) {
                        _byId.Remove(_history[i].Id);
                    }
                    _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
                }

                if (_active == null) {
                    _active = item;
                    _activeShownAt = now;
                    toShowNow = item;
                } else {
                    _queue.Enqueue(item);
                }
            }

            if (toShowNow != null && _presenter != null) {
                _presenter.ShowBalloon((int)_displayTimeout.TotalMilliseconds, toShowNow.Title, toShowNow.Detail);
            }
            return true;
        }

        /// <summary>
        /// Explicit ID-addressed click handler (zero ambiguity even after timeouts).
        /// </summary>
        public NotificationItem HandleNotificationClicked(string notificationId) {
            if (string.IsNullOrEmpty(notificationId)) return HandleBalloonClicked();

            NotificationItem target = null;
            NotificationItem nextToShow = null;
            bool silencedNow = IsCurrentlySilenced();

            lock (_sync) {
                DateTime now = _clock.Now;
                PruneExpiredTimeoutsLocked(now);
                if (!_byId.TryGetValue(notificationId, out target)) return null;
                target.Clicked = true;

                if (_active != null && string.Equals(_active.Id, notificationId, StringComparison.Ordinal)) {
                    _active = null;
                    if (silencedNow) {
                        _queue.Clear();
                        _unackedTimeouts.Clear();
                    } else if (_queue.Count > 0) {
                        nextToShow = _queue.Dequeue();
                        ApplyRedaction(nextToShow);
                        _active = nextToShow;
                        _activeShownAt = now;
                    }
                } else if (_unackedTimeouts.Count > 0) {
                    _unackedTimeouts.Dequeue();
                }
            }

            InvokeClickOrFallback(target);

            if (nextToShow != null && _presenter != null) {
                _presenter.ShowBalloon((int)_displayTimeout.TotalMilliseconds, nextToShow.Title, nextToShow.Detail);
            }
            return target;
        }

        /// <summary>
        /// Explicit ID-addressed close handler (never affects a different active notification).
        /// </summary>
        public void HandleNotificationClosed(string notificationId) {
            if (string.IsNullOrEmpty(notificationId)) {
                HandleBalloonClosed();
                return;
            }

            NotificationItem nextToShow = null;
            bool silencedNow = IsCurrentlySilenced();

            lock (_sync) {
                DateTime now = _clock.Now;
                PruneExpiredTimeoutsLocked(now);
                if (silencedNow) {
                    _queue.Clear();
                    _active = null;
                    _unackedTimeouts.Clear();
                    return;
                }

                if (_active != null && string.Equals(_active.Id, notificationId, StringComparison.Ordinal)) {
                    _active = null;
                    if (_queue.Count > 0) {
                        nextToShow = _queue.Dequeue();
                        ApplyRedaction(nextToShow);
                        _active = nextToShow;
                        _activeShownAt = now;
                    }
                } else if (_unackedTimeouts.Count > 0) {
                    _unackedTimeouts.Dequeue();
                }
            }

            if (nextToShow != null && _presenter != null) {
                _presenter.ShowBalloon((int)_displayTimeout.TotalMilliseconds, nextToShow.Title, nextToShow.Detail);
            }
        }

        /// <summary>
        /// Anonymous OS balloon click callback (NotifyIcon.BalloonTipClicked carries no ID).
        /// If an unacknowledged timed-out balloon (even across a brief idle gap) makes attribution
        /// ambiguous, opens the selectable list via FallbackClickAction without executing or skipping _active.
        /// </summary>
        public NotificationItem HandleBalloonClicked() {
            NotificationItem clicked = null;
            NotificationItem nextToShow = null;
            bool ambiguous = false;
            bool silencedNow = IsCurrentlySilenced();

            lock (_sync) {
                DateTime now = _clock.Now;
                PruneExpiredTimeoutsLocked(now);

                if (_unackedTimeouts.Count > 0) {
                    _unackedTimeouts.Dequeue();
                    ambiguous = true;
                } else {
                    clicked = _active;
                    _active = null;
                    if (clicked != null) clicked.Clicked = true;

                    if (silencedNow) {
                        _queue.Clear();
                    } else if (_queue.Count > 0) {
                        nextToShow = _queue.Dequeue();
                        ApplyRedaction(nextToShow);
                        _active = nextToShow;
                        _activeShownAt = now;
                    }
                }
            }

            if (ambiguous) {
                InvokeFallback();
                return null;
            }

            InvokeClickOrFallback(clicked);

            if (nextToShow != null && _presenter != null) {
                _presenter.ShowBalloon((int)_displayTimeout.TotalMilliseconds, nextToShow.Title, nextToShow.Detail);
            }

            return clicked;
        }

        /// <summary>
        /// Anonymous OS balloon close callback (NotifyIcon.BalloonTipClosed carries no ID).
        /// Accounts first for any unacknowledged timed-out balloon (including across brief idle gaps)
        /// so delayed OS close callbacks never skip the currently active balloon.
        /// </summary>
        public void HandleBalloonClosed() {
            NotificationItem nextToShow = null;
            bool silencedNow = IsCurrentlySilenced();

            lock (_sync) {
                DateTime now = _clock.Now;
                PruneExpiredTimeoutsLocked(now);

                if (silencedNow) {
                    _queue.Clear();
                    _active = null;
                    _unackedTimeouts.Clear();
                    return;
                }

                if (_unackedTimeouts.Count > 0) {
                    _unackedTimeouts.Dequeue();
                    return;
                }

                _active = null;
                if (_queue.Count > 0) {
                    nextToShow = _queue.Dequeue();
                    ApplyRedaction(nextToShow);
                    _active = nextToShow;
                    _activeShownAt = now;
                }
            }

            if (nextToShow != null && _presenter != null) {
                _presenter.ShowBalloon((int)_displayTimeout.TotalMilliseconds, nextToShow.Title, nextToShow.Detail);
            }
        }

        public void Tick() {
            NotificationItem nextToShow = null;
            bool silencedNow = IsCurrentlySilenced();

            lock (_sync) {
                DateTime now = _clock.Now;
                PruneDedupeLocked(now);
                PruneExpiredTimeoutsLocked(now);

                if (silencedNow) {
                    _queue.Clear();
                    _active = null;
                    _unackedTimeouts.Clear();
                    return;
                }

                if (_active != null && (now - _activeShownAt) >= _displayTimeout) {
                    _active = null;
                    // Record unacknowledged timeout EVEN when queue is currently empty,
                    // so a late OS callback arriving after a brief idle gap cannot misroute or skip a new notification!
                    _unackedTimeouts.Enqueue(now);

                    if (_queue.Count > 0) {
                        nextToShow = _queue.Dequeue();
                        ApplyRedaction(nextToShow);
                        _active = nextToShow;
                        _activeShownAt = now;
                    }
                }
            }

            if (nextToShow != null && _presenter != null) {
                _presenter.ShowBalloon((int)_displayTimeout.TotalMilliseconds, nextToShow.Title, nextToShow.Detail);
            }
        }

        private void InvokeClickOrFallback(NotificationItem item) {
            if (item != null && item.OnClick != null) {
                try {
                    item.OnClick();
                } catch (Exception ex) {
                    Local.LogError("Notification OnClick " + item.TargetKind + ":" + item.TargetId, ex);
                }
            } else {
                InvokeFallback();
            }
        }

        private void InvokeFallback() {
            Action fb = FallbackClickAction;
            if (fb == null) return;
            try {
                fb();
            } catch (Exception ex) {
                Local.LogError("Notification FallbackClick", ex);
            }
        }

        public void ResetDedupeForTest() {
            lock (_sync) {
                _dedupeSeen.Clear();
            }
        }

        private void PruneDedupeLocked(DateTime now) {
            if (_dedupeSeen.Count == 0) return;
            DateTime expire = now.AddHours(-24);
            List<string> stale = null;
            foreach (var kv in _dedupeSeen) {
                if (kv.Value < expire) {
                    if (stale == null) stale = new List<string>();
                    stale.Add(kv.Key);
                }
            }
            if (stale != null) {
                for (int i = 0; i < stale.Count; i++) {
                    _dedupeSeen.Remove(stale[i]);
                }
            }
        }
    }
}
