using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Ice {
    public enum PendingRequestKind {
        ExecApproval,
        PatchApproval,
        UserInput,
        UserInputAsync,
        Permissions
    }

    public sealed class PendingRequest {
        public string StorageKey;
        public string TurnKey;
        public PendingRequestKind Kind;
        public string RequestId;
        public bool IsAnonymous;
        public DateTime CreatedAt;
    }

    public enum TurnEventKind {
        Completed,
        WaitingApproval,
        NoProgress,
        StatusUnknown
    }

    public sealed class TurnEvent {
        public string SessionId;
        public string TurnKey;
        public string Title;
        public TurnEventKind Kind;
        public DateTime Timestamp;
        public string Detail;
        public string DedupeKey;
    }

    public sealed class Turn {
        public string Id = "";
        public string State = "空闲";
        public string Title = "";
        public string Key = "";
        public string Source = "";
        public string StatusDetail = "";
        public DateTime Start;
        public DateTime End;
        public DateTime LastEvent;
        public DateTime LastProgress;
        public int Done;
        public int PendingCount;
        public string PendingSignature = "";
        public int UnknownEventCount;

        // Backward-compatible property:
        // Reading returns LastProgress (falling back to LastEvent if no progress timestamp exists).
        // Setting updates both LastProgress and LastEvent so existing tests work seamlessly.
        public DateTime Last {
            get { return LastProgress != DateTime.MinValue ? LastProgress : LastEvent; }
            set {
                LastProgress = value;
                LastEvent = value;
            }
        }

        public bool Active {
            get { return State == "运行中" || State == "等待确认"; }
        }

        public bool Stale(int minutes) {
            return Stale(minutes, DateTime.Now, DateTime.MinValue);
        }

        public bool Stale(int minutes, DateTime now, DateTime resumeGraceUntil) {
            if (State != "运行中") return false;
            if (resumeGraceUntil != DateTime.MinValue && now < resumeGraceUntil) return false;
            DateTime basis = LastProgress != DateTime.MinValue ? LastProgress : Start;
            if (basis == DateTime.MinValue) return false;
            return (now - basis).TotalMinutes >= minutes;
        }

        public Turn Copy() {
            return (Turn)MemberwiseClone();
        }
    }

    public sealed class Tail {
        private static readonly HashSet<string> HeartbeatEventTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "token_count", "rate_limits", "usage", "usage_update", "heartbeat",
            "ping", "keepalive", "telemetry", "metrics", "status_tick", "turn_context"
        };

        private static readonly HashSet<string> ProgressEventTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "agent_message", "agent_reasoning", "user_message",
            "exec_command_begin", "exec_command_output_delta", "exec_command_end",
            "patch_apply_begin", "patch_apply_end",
            "mcp_tool_call_begin", "mcp_tool_call_end",
            "web_search_begin", "web_search_end",
            "item_started", "item_completed", "plan_update", "turn_diff"
        };

        private static readonly Regex AcceptedTrueRegex = new Regex("\"accepted\"\\s*:\\s*true", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReplyIdAttrRegex = new Regex("(?:call_id|request_id|id)\\s*=\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReplyIdTagRegex = new Regex("<(?:call_id|request_id)>([^<]+)</(?:call_id|request_id)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private const string ReplyOpenPrefix = "<send_user_message_question_reply";
        private const string ReplyCloseTag = "</send_user_message_question_reply>";

        private readonly IClock _clock;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 12 * 1024 * 1024 };
        private readonly Dictionary<DateTime, HashSet<string>> _finishedByDay = new Dictionary<DateTime, HashSet<string>>();
        private readonly HashSet<string> _emittedCompletedTurns = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<PendingRequest> _pendingRequests = new List<PendingRequest>();
        private readonly Queue<TurnEvent> _events = new Queue<TurnEvent>();

        private long _offset;
        private bool _ignored;
        private string _day = "";
        private int _anonSeq;
        private bool _hasFileIdentity;
        private FileIdentity _fileIdentity;
        private int _consecutiveReadErrors;

        public Turn Item = new Turn();
        public HashSet<string> pending = new HashSet<string>(StringComparer.Ordinal);

        public Tail() : this(SystemClock.Instance) { }

        public Tail(IClock clock) {
            _clock = clock ?? SystemClock.Instance;
            _day = _clock.Today.ToString("yyyyMMdd");
        }

        public bool Ignored { get { return _ignored; } }
        public int ConsecutiveReadErrors { get { return _consecutiveReadErrors; } }

        public List<TurnEvent> DrainEvents() {
            var list = new List<TurnEvent>(_events.Count);
            while (_events.Count > 0) list.Add(_events.Dequeue());
            return list;
        }

        public static string Str(Dictionary<string, object> d, string k) {
            if (d == null) return "";
            object o;
            return d.TryGetValue(k, out o) && o != null ? o.ToString() : "";
        }

        private static string ExtractRequestId(Dictionary<string, object> d) {
            if (d == null) return "";
            string[] keys = new string[] { "call_id", "request_id", "approval_id", "id", "item_id" };
            for (int i = 0; i < keys.Length; i++) {
                string v = Str(d, keys[i]).Trim();
                if (v.Length > 0) return v;
            }
            return "";
        }

        private static List<string> ExtractMessageTextBlocks(Dictionary<string, object> d) {
            var blocks = new List<string>();
            if (d == null) return blocks;
            object raw;
            if (!d.TryGetValue("content", out raw) || raw == null) return blocks;

            string str = raw as string;
            if (str != null) {
                if (str.Length > 0) blocks.Add(str);
                return blocks;
            }

            // JavaScriptSerializer deserializes JSON arrays as System.Collections.ArrayList (IList), NOT object[]!
            IList list = raw as IList;
            if (list != null) {
                for (int i = 0; i < list.Count; i++) {
                    object elem = list[i];
                    if (elem == null) continue;
                    string sElem = elem as string;
                    if (sElem != null) {
                        if (sElem.Length > 0) blocks.Add(sElem);
                        continue;
                    }
                    var part = elem as Dictionary<string, object>;
                    if (part == null) continue;
                    string partType = Str(part, "type");
                    if (partType.Length > 0
                        && !string.Equals(partType, "input_text", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(partType, "text", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    string txt = Str(part, "text");
                    if (txt.Length > 0) blocks.Add(txt);
                }
            }

            return blocks;
        }

        private static bool IsAsyncAcceptedAck(string output) {
            if (string.IsNullOrWhiteSpace(output)) return false;
            return AcceptedTrueRegex.IsMatch(output);
        }

        private static bool TryParseStructuredQuestionReply(
            string contentText,
            JavaScriptSerializer json,
            out List<string> resolvedIds,
            out bool hasExplicitIds) {

            resolvedIds = new List<string>();
            hasExplicitIds = false;
            if (string.IsNullOrWhiteSpace(contentText)) return false;

            string trimmed = contentText.Trim();
            if (!trimmed.StartsWith(ReplyOpenPrefix, StringComparison.Ordinal)) return false;
            if (trimmed.Length <= ReplyOpenPrefix.Length) return false;

            // Strict tag name boundary: next char MUST be '>' or whitespace (rejects <send_user_message_question_reply_book>!)
            char boundary = trimmed[ReplyOpenPrefix.Length];
            if (boundary != '>' && !char.IsWhiteSpace(boundary)) return false;

            int openEnd = trimmed.IndexOf('>', ReplyOpenPrefix.Length);
            if (openEnd < 0) return false;

            string attrPart = trimmed.Substring(ReplyOpenPrefix.Length, openEnd - ReplyOpenPrefix.Length);
            if (attrPart.IndexOf('<') >= 0) return false;

            // Backward-compatible minimal bare envelope "<send_user_message_question_reply>"
            if (openEnd == trimmed.Length - 1) {
                var bareIds = new HashSet<string>(StringComparer.Ordinal);
                Match am = ReplyIdAttrRegex.Match(attrPart);
                if (am.Success) {
                    string v = am.Groups[1].Value.Trim();
                    if (v.Length > 0) {
                        bareIds.Add(v);
                        hasExplicitIds = true;
                    }
                }
                resolvedIds.AddRange(bareIds);
                return true;
            }

            // Non-minimal envelope MUST be properly closed with </send_user_message_question_reply>
            if (!trimmed.EndsWith(ReplyCloseTag, StringComparison.Ordinal)) return false;
            int innerStart = openEnd + 1;
            int innerLen = trimmed.Length - innerStart - ReplyCloseTag.Length;
            if (innerLen < 0) return false;

            string inner = trimmed.Substring(innerStart, innerLen).Trim();
            var idSet = new HashSet<string>(StringComparer.Ordinal);

            Match attrMatch = ReplyIdAttrRegex.Match(attrPart);
            if (attrMatch.Success) {
                string v = attrMatch.Groups[1].Value.Trim();
                if (v.Length > 0) {
                    idSet.Add(v);
                    hasExplicitIds = true;
                }
            }

            if (inner.Length > 0) {
                if (inner[0] == '[' || inner[0] == '{') {
                    try {
                        object parsed = json.DeserializeObject(inner);
                        CollectReplyIdsFromJsonObject(parsed, json, idSet, ref hasExplicitIds);
                    } catch {
                        // Malformed JSON inside reply envelope: treat as unattributed explicit payload (do not guess).
                        hasExplicitIds = true;
                    }
                } else {
                    MatchCollection tagMatches = ReplyIdTagRegex.Matches(inner);
                    for (int i = 0; i < tagMatches.Count; i++) {
                        string v = tagMatches[i].Groups[1].Value.Trim();
                        if (v.Length > 0) {
                            idSet.Add(v);
                            hasExplicitIds = true;
                        }
                    }
                    if (idSet.Count == 0) {
                        // Non-empty body with no attributable call_id/request_id: do NOT guess-clear a pending request!
                        hasExplicitIds = true;
                    }
                }
            }

            resolvedIds.AddRange(idSet);
            return true;
        }

        private static void CollectReplyIdsFromJsonObject(
            object node,
            JavaScriptSerializer json,
            HashSet<string> ids,
            ref bool hasExplicitIds) {

            if (node == null) return;

            IList list = node as IList;
            if (list != null) {
                for (int i = 0; i < list.Count; i++) {
                    CollectReplyIdsFromJsonObject(list[i], json, ids, ref hasExplicitIds);
                }
                return;
            }

            var dict = node as Dictionary<string, object>;
            if (dict == null) return;

            // Real Codex reply items carry questionItemId = "[\"request_user_input_async\",\"call_B\",\"0\"]"
            object qidObj;
            if (dict.TryGetValue("questionItemId", out qidObj) || dict.TryGetValue("question_item_id", out qidObj)) {
                hasExplicitIds = true;
                ExtractIdFromQuestionItemId(qidObj, json, ids);
            }

            string[] directKeys = new string[] { "call_id", "callId", "request_id", "requestId", "id" };
            for (int i = 0; i < directKeys.Length; i++) {
                string v = Str(dict, directKeys[i]).Trim();
                if (v.Length > 0) {
                    hasExplicitIds = true;
                    ids.Add(v);
                }
            }

            // Support wrapped containers such as { "answers": [...] } or { "replies": [...] }
            string[] nestedContainers = new string[] { "answers", "replies", "items" };
            for (int i = 0; i < nestedContainers.Length; i++) {
                object nested;
                if (dict.TryGetValue(nestedContainers[i], out nested) && nested is IList) {
                    CollectReplyIdsFromJsonObject(nested, json, ids, ref hasExplicitIds);
                }
            }
        }

        private static void ExtractIdFromQuestionItemId(object rawQid, JavaScriptSerializer json, HashSet<string> ids) {
            if (rawQid == null) return;

            IList qList = rawQid as IList;
            if (qList == null) {
                string qStr = rawQid as string;
                if (string.IsNullOrWhiteSpace(qStr)) return;
                qStr = qStr.Trim();
                if (qStr[0] == '[') {
                    try {
                        qList = json.DeserializeObject(qStr) as IList;
                    } catch {
                        return;
                    }
                } else {
                    ids.Add(qStr);
                    return;
                }
            }

            if (qList == null || qList.Count == 0) return;
            if (qList.Count >= 2 && qList[1] != null) {
                string callId = qList[1].ToString().Trim();
                if (callId.Length > 0) ids.Add(callId);
            } else if (qList.Count == 1 && qList[0] != null) {
                string single = qList[0].ToString().Trim();
                if (single.Length > 0) ids.Add(single);
            }
        }

        private void SyncPendingShadow() {
            pending.Clear();
            var keys = new List<string>(_pendingRequests.Count);
            for (int i = 0; i < _pendingRequests.Count; i++) {
                pending.Add(_pendingRequests[i].StorageKey);
                keys.Add(_pendingRequests[i].StorageKey);
            }
            keys.Sort(StringComparer.Ordinal);
            Item.PendingCount = _pendingRequests.Count;
            Item.PendingSignature = keys.Count == 0 ? "" : string.Join(",", keys);
        }

        private void ClearPending() {
            _pendingRequests.Clear();
            SyncPendingShadow();
        }

        private void AddPending(PendingRequestKind kind, string requestId, DateTime tm) {
            string turnKey = Item.Key ?? "";
            bool isAnon = string.IsNullOrEmpty(requestId);
            string idPart = isAnon ? ("anon#" + (++_anonSeq)) : requestId;
            string groupTag = (kind == PendingRequestKind.UserInput || kind == PendingRequestKind.UserInputAsync)
                ? "UserInput"
                : kind.ToString();
            string storageKey = turnKey + "|" + groupTag + "|" + idPart;

            for (int i = 0; i < _pendingRequests.Count; i++) {
                if (string.Equals(_pendingRequests[i].StorageKey, storageKey, StringComparison.Ordinal)) {
                    // Preserve UserInputAsync specificity if function_call_async arrives with same id
                    if (kind == PendingRequestKind.UserInputAsync) {
                        _pendingRequests[i].Kind = PendingRequestKind.UserInputAsync;
                    }
                    return;
                }
            }

            _pendingRequests.Add(new PendingRequest {
                StorageKey = storageKey,
                TurnKey = turnKey,
                Kind = kind,
                RequestId = isAnon ? "" : requestId,
                IsAnonymous = isAnon,
                CreatedAt = tm
            });
            SyncPendingShadow();
        }

        private bool ResolvePending(PendingRequestKind kind, string requestId, bool allowSoleMatch) {
            return ResolvePendingMatching(
                delegate(PendingRequest r) { return r.Kind == kind; },
                requestId,
                allowSoleMatch);
        }

        private bool ResolvePendingUserInput(string requestId, bool allowSoleMatch, bool preferAsync = false) {
            if (preferAsync) {
                if (ResolvePendingMatching(
                    delegate(PendingRequest r) { return r.Kind == PendingRequestKind.UserInputAsync; },
                    requestId,
                    allowSoleMatch)) {
                    return true;
                }
            }
            return ResolvePendingMatching(
                delegate(PendingRequest r) {
                    return r.Kind == PendingRequestKind.UserInput || r.Kind == PendingRequestKind.UserInputAsync;
                },
                requestId,
                allowSoleMatch);
        }

        private bool ResolvePendingMatching(Func<PendingRequest, bool> predicate, string requestId, bool allowSoleMatch) {
            if (_pendingRequests.Count == 0) return false;

            if (!string.IsNullOrEmpty(requestId)) {
                // Exact ID match first
                for (int i = 0; i < _pendingRequests.Count; i++) {
                    PendingRequest r = _pendingRequests[i];
                    if (predicate(r) && !r.IsAnonymous && string.Equals(r.RequestId, requestId, StringComparison.Ordinal)) {
                        _pendingRequests.RemoveAt(i);
                        SyncPendingShadow();
                        return true;
                    }
                }
                // If response has an explicit ID that didn't match any keyed request, only match a sole anonymous request
                if (allowSoleMatch) {
                    int anonIdx = -1;
                    int anonCount = 0;
                    for (int i = 0; i < _pendingRequests.Count; i++) {
                        if (predicate(_pendingRequests[i]) && _pendingRequests[i].IsAnonymous) {
                            anonIdx = i;
                            anonCount++;
                        }
                    }
                    if (anonCount == 1) {
                        _pendingRequests.RemoveAt(anonIdx);
                        SyncPendingShadow();
                        return true;
                    }
                }
                return false;
            }

            if (!allowSoleMatch) return false;

            // Missing requestId in response -> conservative:
            // Only resolve when there is a single matching pending request of this kind (or a single anonymous one if no keyed ones conflict).
            int matchIdx = -1;
            int matchCount = 0;
            int firstAnonIdx = -1;
            int anonOnlyCount = 0;
            for (int i = 0; i < _pendingRequests.Count; i++) {
                if (!predicate(_pendingRequests[i])) continue;
                matchIdx = i;
                matchCount++;
                if (_pendingRequests[i].IsAnonymous) {
                    if (firstAnonIdx < 0) firstAnonIdx = i;
                    anonOnlyCount++;
                }
            }

            if (matchCount == 1) {
                _pendingRequests.RemoveAt(matchIdx);
                SyncPendingShadow();
                return true;
            }
            if (anonOnlyCount == 1 && matchCount == anonOnlyCount) {
                _pendingRequests.RemoveAt(firstAnonIdx);
                SyncPendingShadow();
                return true;
            }
            return false;
        }

        private void RollDayIfNeeded() {
            DateTime today = _clock.Today;
            string todayKey = today.ToString("yyyyMMdd");
            if (_day == todayKey) return;

            _day = todayKey;
            // Prune day buckets older than 2 days without losing active turn state or resetting file offset!
            var oldDays = _finishedByDay.Keys.Where(d => d < today.AddDays(-1)).ToList();
            for (int i = 0; i < oldDays.Count; i++) {
                _finishedByDay.Remove(oldDays[i]);
            }
            HashSet<string> todaySet;
            Item.Done = _finishedByDay.TryGetValue(today, out todaySet) ? todaySet.Count : 0;
        }

        private void RecordCompletion(string resolvedTurnKey, DateTime tm) {
            RollDayIfNeeded();
            DateTime eventDay = tm.Date;
            HashSet<string> daySet;
            if (!_finishedByDay.TryGetValue(eventDay, out daySet)) {
                daySet = new HashSet<string>(StringComparer.Ordinal);
                _finishedByDay[eventDay] = daySet;
            }

            if (daySet.Add(resolvedTurnKey)) {
                if (eventDay == _clock.Today) {
                    Item.Done = daySet.Count;
                }
                string dedupe = (Item.Id ?? "") + "|complete|" + resolvedTurnKey;
                if (_emittedCompletedTurns.Add(dedupe)) {
                    _events.Enqueue(new TurnEvent {
                        SessionId = Item.Id,
                        TurnKey = resolvedTurnKey,
                        Title = Item.Title,
                        Kind = TurnEventKind.Completed,
                        Timestamp = tm,
                        Detail = "任务已完成",
                        DedupeKey = dedupe
                    });
                }
            }
        }

        public void Accept(string line) {
            if (string.IsNullOrEmpty(line) || line.Length < 20 || _ignored) return;
            RollDayIfNeeded();

            Dictionary<string, object> root = _json.Deserialize<Dictionary<string, object>>(line);
            if (root == null) return;

            string cat = Str(root, "type");
            if (cat != "event_msg" && cat != "response_item" && cat != "session_meta") return;

            object payloadObj;
            if (!root.TryGetValue("payload", out payloadObj)) return;
            var d = payloadObj as Dictionary<string, object>;
            if (d == null) return;

            if (cat == "session_meta") {
                object srcObj;
                d.TryGetValue("source", out srcObj);
                string source = srcObj != null ? srcObj.ToString() : "";
                if (srcObj is Dictionary<string, object>
                    || source == "exec"
                    || source == "subagent"
                    || source == "memory_consolidation") {
                    _ignored = true;
                    return;
                }
                if (!string.IsNullOrEmpty(source)) Item.Source = source;
                return;
            }

            DateTime tm;
            if (!DateTime.TryParse(
                Str(root, "timestamp"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out tm)) {
                return;
            }
            tm = tm.ToLocalTime();

            string kind = Str(d, "type");
            string eventTurnId = Str(d, "turn_id");

            if (cat == "event_msg") {
                if (kind == "task_started" || kind == "turn_started") {
                    Item.Start = tm;
                    Item.Key = eventTurnId.Length > 0 ? eventTurnId : tm.Ticks.ToString();
                    Item.State = "运行中";
                    Item.StatusDetail = "";
                    ClearPending();
                    Item.LastEvent = tm;
                    Item.LastProgress = tm;
                    return;
                }

                if (kind == "task_complete" || kind == "turn_completed" || kind == "turn_aborted" || kind == "task_failed" || kind == "turn_cancelled") {
                    bool success = kind == "task_complete" || kind == "turn_completed";
                    string resolvedKey = eventTurnId.Length > 0
                        ? eventTurnId
                        : (Item.Key.Length > 0 ? Item.Key : tm.Ticks.ToString());

                    if (success) {
                        RecordCompletion(resolvedKey, tm);
                    }

                    // Ignore stale completion for a previous turn while a newer turn is already active
                    if (eventTurnId.Length > 0 && Item.Key.Length > 0
                        && !string.Equals(eventTurnId, Item.Key, StringComparison.Ordinal)
                        && Item.Active) {
                        Item.LastEvent = tm;
                        return;
                    }

                    Item.State = success ? "已完成" : ((kind == "turn_aborted" || kind == "turn_cancelled") ? "已停止" : "失败");
                    Item.End = tm;
                    Item.StatusDetail = "";
                    ClearPending();
                    Item.LastEvent = tm;
                    Item.LastProgress = tm;
                    return;
                }

                // Cross-turn late event guard: never let an older turn mutate current turn's pending/state
                if (eventTurnId.Length > 0 && Item.Key.Length > 0
                    && !string.Equals(eventTurnId, Item.Key, StringComparison.Ordinal)) {
                    Item.LastEvent = tm;
                    return;
                }

                // Pure heartbeat / telemetry event: updates LastEvent ONLY, never resets LastProgress!
                if (HeartbeatEventTypes.Contains(kind)) {
                    Item.LastEvent = tm;
                    return;
                }

                bool isRealProgress = false;
                string reqId = ExtractRequestId(d);

                if (Item.Active) {
                    if (kind == "exec_approval_request") {
                        AddPending(PendingRequestKind.ExecApproval, reqId, tm);
                        isRealProgress = true;
                    } else if (kind == "apply_patch_approval_request") {
                        AddPending(PendingRequestKind.PatchApproval, reqId, tm);
                        isRealProgress = true;
                    } else if (kind == "request_user_input") {
                        AddPending(PendingRequestKind.UserInput, reqId, tm);
                        isRealProgress = true;
                    } else if (kind == "request_permissions") {
                        AddPending(PendingRequestKind.Permissions, reqId, tm);
                        isRealProgress = true;
                    } else if (kind == "exec_approval_response") {
                        ResolvePending(PendingRequestKind.ExecApproval, reqId, true);
                        isRealProgress = true;
                    } else if (kind == "apply_patch_approval_response") {
                        ResolvePending(PendingRequestKind.PatchApproval, reqId, true);
                        isRealProgress = true;
                    } else if (kind == "user_input_response") {
                        ResolvePendingUserInput(reqId, true, false);
                        isRealProgress = true;
                    } else if (kind == "permissions_response") {
                        ResolvePending(PendingRequestKind.Permissions, reqId, true);
                        isRealProgress = true;
                    } else if (kind == "exec_command_begin" || kind == "exec_command_end") {
                        // Only resolve a matching ExecApproval when call_id matches; never clear UserInput/other requests!
                        if (!string.IsNullOrEmpty(reqId)) {
                            ResolvePending(PendingRequestKind.ExecApproval, reqId, false);
                        }
                        isRealProgress = true;
                    } else if (kind == "patch_apply_begin" || kind == "patch_apply_end") {
                        if (!string.IsNullOrEmpty(reqId)) {
                            ResolvePending(PendingRequestKind.PatchApproval, reqId, false);
                        }
                        isRealProgress = true;
                    } else if (ProgressEventTypes.Contains(kind)) {
                        isRealProgress = true;
                    } else {
                        Item.UnknownEventCount++;
                    }
                } else if (ProgressEventTypes.Contains(kind)) {
                    isRealProgress = true;
                } else {
                    Item.UnknownEventCount++;
                }

                if (Item.Active) {
                    Item.State = _pendingRequests.Count == 0 ? "运行中" : "等待确认";
                    Item.StatusDetail = "";
                }
                Item.LastEvent = tm;
                if (isRealProgress) Item.LastProgress = tm;
                return;
            }

            // response_item
            if (cat == "response_item") {
                if (eventTurnId.Length > 0 && Item.Key.Length > 0
                    && !string.Equals(eventTurnId, Item.Key, StringComparison.Ordinal)) {
                    Item.LastEvent = tm;
                    return;
                }

                string name = Str(d, "name");
                string callId = ExtractRequestId(d);
                bool isRealProgress = false;

                if (kind == "function_call") {
                    if (Item.Active) {
                        if (name == "request_user_input_async") {
                            AddPending(PendingRequestKind.UserInputAsync, callId, tm);
                        } else if (name == "request_user_input") {
                            AddPending(PendingRequestKind.UserInput, callId, tm);
                        } else if (name == "request_permissions") {
                            AddPending(PendingRequestKind.Permissions, callId, tm);
                        }
                    }
                    isRealProgress = true;
                } else if (kind == "function_call_output") {
                    string output = Str(d, "output");
                    if (Item.Active && !IsAsyncAcceptedAck(output)) {
                        if (!string.IsNullOrEmpty(callId)) {
                            // Match by exact call_id across UserInput / UserInputAsync / Permissions
                            bool resolved = ResolvePendingMatching(
                                delegate(PendingRequest r) {
                                    return r.Kind == PendingRequestKind.UserInput
                                        || r.Kind == PendingRequestKind.Permissions
                                        || r.Kind == PendingRequestKind.UserInputAsync;
                                },
                                callId,
                                false);
                            if (!resolved) {
                                // Tool output for another normal tool call — does not touch pending approvals
                            }
                        } else {
                            // Conservative: only if there is a single anonymous synchronous UserInput or Permissions
                            ResolvePendingMatching(
                                delegate(PendingRequest r) {
                                    return r.Kind == PendingRequestKind.UserInput
                                        || r.Kind == PendingRequestKind.Permissions;
                                },
                                "",
                                true);
                        }
                    }
                    isRealProgress = true;
                } else if (kind == "message") {
                    string role = Str(d, "role");
                    List<string> blocks = ExtractMessageTextBlocks(d);
                    if (Item.Active && string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)) {
                        for (int bi = 0; bi < blocks.Count; bi++) {
                            List<string> replyIds;
                            bool hasExplicitIds;
                            if (TryParseStructuredQuestionReply(blocks[bi], _json, out replyIds, out hasExplicitIds)) {
                                if (replyIds.Count > 0) {
                                    // Resolve each exact referenced question/request ID only (rejects unrelated/late IDs!)
                                    for (int ri = 0; ri < replyIds.Count; ri++) {
                                        ResolvePendingUserInput(replyIds[ri], false, true);
                                    }
                                } else if (!hasExplicitIds) {
                                    // Unattributed legacy bare reply envelope: conservative sole-match only
                                    ResolvePendingUserInput("", true, true);
                                }
                            }
                        }
                    }
                    isRealProgress = true;
                } else if (kind == "reasoning" || kind == "custom_tool_call" || kind == "custom_tool_call_output"
                    || kind == "local_shell_call" || kind == "web_search_call") {
                    isRealProgress = true;
                } else {
                    Item.UnknownEventCount++;
                }

                if (Item.Active) {
                    Item.State = _pendingRequests.Count == 0 ? "运行中" : "等待确认";
                    Item.StatusDetail = "";
                }
                Item.LastEvent = tm;
                if (isRealProgress) Item.LastProgress = tm;
            }
        }

        public bool Read(string file) {
            if (_ignored) return true;
            RollDayIfNeeded();

            try {
                if (!File.Exists(file)) {
                    HandleReadFailure(true, "会话日志文件已丢失");
                    return false;
                }

                FileIdentity currentId;
                Guard.TryGetIdentity(file, out currentId);

                using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    _consecutiveReadErrors = 0;
                    long len = s.Length;
                    bool fileReplaced = _hasFileIdentity && currentId.Valid && !currentId.IsSamePhysicalFile(_fileIdentity);

                    if (fileReplaced || len < _offset) {
                        _offset = 0;
                        ClearPending();
                        Item.State = "空闲";
                        Item.Key = "";
                        Item.StatusDetail = "";
                        if (currentId.Valid) {
                            _fileIdentity = currentId;
                            _hasFileIdentity = true;
                        }
                    } else if (!_hasFileIdentity && currentId.Valid) {
                        _fileIdentity = currentId;
                        _hasFileIdentity = true;
                    }

                    if (len == 0 || len == _offset) return true;

                    s.Position = _offset;
                    byte[] buf = new byte[65536];
                    using (var line = new MemoryStream()) {
                        bool skip = false;
                        while (s.Position < len) {
                            int n = s.Read(buf, 0, (int)Math.Min(buf.Length, len - s.Position));
                            if (n <= 0) break;
                            int j = 0;
                            for (int i = 0; i < n; i++) {
                                if (buf[i] == 10) {
                                    if (!skip) {
                                        int segLen = i - j;
                                        if (segLen > 0) line.Write(buf, j, segLen);
                                        int totalLen = (int)line.Length;
                                        byte[] rawBuf = line.GetBuffer();
                                        if (totalLen > 0 && rawBuf[totalLen - 1] == 13) totalLen--;
                                        if (totalLen > 0) {
                                            try {
                                                Accept(Encoding.UTF8.GetString(rawBuf, 0, totalLen));
                                            } catch (ArgumentException) {
                                            } catch (InvalidOperationException) {
                                            }
                                        }
                                    }
                                    _offset = s.Position - n + i + 1;
                                    if (_ignored) return true;
                                    line.SetLength(0);
                                    j = i + 1;
                                    skip = false;
                                }
                            }
                            if (line.Length + (n - j) > 10 * 1024 * 1024) skip = true;
                            if (!skip && n - j > 0) line.Write(buf, j, n - j);
                        }
                    }
                }
                return true;
            } catch (FileNotFoundException) {
                HandleReadFailure(true, "会话日志文件已丢失");
                return false;
            } catch (DirectoryNotFoundException) {
                HandleReadFailure(true, "会话日志目录不可访问");
                return false;
            } catch (Exception ex) {
                Local.LogError("Tail.Read " + Path.GetFileName(file), ex);
                HandleReadFailure(false, "会话日志暂时无法读取");
                return false;
            }
        }

        private void HandleReadFailure(bool missing, string detail) {
            _consecutiveReadErrors++;
            if (Item.Active && (missing || _consecutiveReadErrors >= 3)) {
                Item.State = "状态未知";
                Item.StatusDetail = detail;
                ClearPending();
            }
        }

        public void MarkHostProcessExited(string detail) {
            if (Item.Active) {
                Item.State = "状态未知";
                Item.StatusDetail = detail;
                ClearPending();
            }
        }
    }

    public sealed class SessionPollResult {
        public List<Turn> Turns = new List<Turn>();
        public List<TurnEvent> Events = new List<TurnEvent>();
        public bool Accessible;
        public int Errors;
        public string HealthWarning = "";
        public DateTime ResumeGraceUntil;
    }

    public interface ISessionSource {
        bool Accessible { get; }
        int Errors { get; }
        string HealthWarning { get; }
        DateTime ResumeGraceUntil { get; }
        void NotifySystemResume();
        SessionPollResult PollWithEvents();
    }

    public sealed class Sessions : ISessionSource {
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int count, out IntPtr stmt, IntPtr end);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text16(IntPtr stmt, int i);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        private const int SQLITE_OK = 0;
        private const int SQLITE_ERROR = 1;
        private const int SQLITE_BUSY = 5;
        private const int SQLITE_LOCKED = 6;
        private const int SQLITE_CORRUPT = 11;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_DONE = 101;

        private readonly IClock _clock;
        private readonly IProcessProbe _processProbe;
        private readonly Dictionary<string, Tail> _trackers = new Dictionary<string, Tail>(StringComparer.OrdinalIgnoreCase);

        public string Base = Path.Combine(Local.Home, ".codex");
        public bool Accessible { get; set; }
        public int Errors { get; set; }
        public string HealthWarning { get; private set; }
        public DateTime ResumeGraceUntil { get; private set; }

        private DateTime _nextDiscover = DateTime.MinValue;
        private DateTime _lastPollWallTime = DateTime.MinValue;

        public Sessions() : this(SystemClock.Instance, RealProcessProbe.Instance) { }

        public Sessions(IClock clock, IProcessProbe processProbe) {
            _clock = clock ?? SystemClock.Instance;
            _processProbe = processProbe;
            HealthWarning = "";
        }

        public int TrackerCount { get { return _trackers.Count; } }

        public static byte[] B(string s) {
            return Encoding.UTF8.GetBytes(s + "\0");
        }

        public void NotifySystemResume() {
            ResumeGraceUntil = _clock.Now.AddSeconds(90);
            _nextDiscover = DateTime.MinValue;
        }

        public void TrackFileForTest(string path, string title) {
            Track(path, title);
        }

        private void Track(string p, string title) {
            if (string.IsNullOrWhiteSpace(p)) return;
            string sessionsPrefix = Path.Combine(Base, "sessions") + Path.DirectorySeparatorChar;
            if (!p.StartsWith(sessionsPrefix, StringComparison.OrdinalIgnoreCase)
                || !p.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                || p.Length < 45) {
                return;
            }
            string f = Path.GetFileNameWithoutExtension(p);
            Guid g;
            if (f.Length < 36 || !Guid.TryParse(f.Substring(f.Length - 36), out g)) return;

            Tail t;
            if (!_trackers.TryGetValue(p, out t)) {
                t = new Tail(_clock);
                t.Item.Id = g.ToString();
                t.Item.Title = "会话 " + g.ToString().Substring(28);
                _trackers[p] = t;
            }
            if (!string.IsNullOrWhiteSpace(title)) {
                t.Item.Title = title.Replace('\r', ' ').Replace('\n', ' ').Trim();
            }
        }

        private void Discover(DateTime now) {
            DateTime cutoff = now.Date.AddDays(-1);
            // Prune expired inactive trackers so memory stays bounded over weeks
            var expired = _trackers
                .Where(x => !x.Value.Item.Active
                    && (x.Value.Ignored || (x.Value.Item.LastEvent != DateTime.MinValue && x.Value.Item.LastEvent < cutoff)
                        || (x.Value.Item.LastEvent == DateTime.MinValue && !File.Exists(x.Key))))
                .Select(x => x.Key)
                .ToArray();
            for (int i = 0; i < expired.Length; i++) {
                _trackers.Remove(expired[i]);
            }

            string sess = Path.Combine(Base, "sessions");
            Accessible = Directory.Exists(sess);
            HealthWarning = "";

            if (Accessible) {
                for (int i = 0; i <= 1; i++) {
                    string folder = Path.Combine(sess, now.Date.AddDays(-i).ToString(@"yyyy\\MM\\dd"));
                    if (!Directory.Exists(folder)) continue;
                    try {
                        foreach (string f in Directory.GetFiles(folder, "rollout-*.jsonl")) {
                            Track(f, null);
                        }
                    } catch (Exception ex) {
                        Local.LogError("Sessions.Discover dir " + folder, ex);
                        HealthWarning = "部分会话目录无权限读取";
                    }
                }
            }

            QuerySqliteIndex(cutoff);
        }

        private void QuerySqliteIndex(DateTime cutoff) {
            string file = Path.Combine(Base, "state_5.sqlite");
            if (!File.Exists(file)) return;

            IntPtr db = IntPtr.Zero;
            IntPtr q = IntPtr.Zero;
            try {
                int openRc = sqlite3_open_v2(B(file), out db, 1, IntPtr.Zero);
                if (openRc != SQLITE_OK) {
                    HealthWarning = (openRc == SQLITE_BUSY || openRc == SQLITE_LOCKED)
                        ? "会话索引繁忙，已降级为目录扫描"
                        : "会话索引不可读取，已降级为目录扫描";
                    return;
                }

                sqlite3_busy_timeout(db, 200);
                long unixCutoff = new DateTimeOffset(cutoff).ToUnixTimeSeconds();
                string sql = "SELECT rollout_path,substr(coalesce(nullif(name,''),title),1,48) "
                    + "FROM threads WHERE archived=0 AND updated_at>=" + unixCutoff
                    + " AND source IN ('vscode','cli','appServer','app_server') "
                    + "ORDER BY updated_at DESC LIMIT 256";

                int prepRc = sqlite3_prepare_v2(db, B(sql), -1, out q, IntPtr.Zero);
                if (prepRc != SQLITE_OK) {
                    if (prepRc == SQLITE_BUSY || prepRc == SQLITE_LOCKED) {
                        HealthWarning = "会话索引数据库繁忙";
                    } else if (prepRc == SQLITE_CORRUPT) {
                        HealthWarning = "会话索引数据库损坏";
                    } else if (prepRc == SQLITE_ERROR) {
                        HealthWarning = "会话索引结构可能已升级，已降级为日志扫描";
                    } else {
                        HealthWarning = "会话索引读取异常(" + prepRc + ")";
                    }
                    return;
                }

                while (true) {
                    int stepRc = sqlite3_step(q);
                    if (stepRc == SQLITE_ROW) {
                        Track(
                            Marshal.PtrToStringUni(sqlite3_column_text16(q, 0)),
                            Marshal.PtrToStringUni(sqlite3_column_text16(q, 1)));
                    } else {
                        if (stepRc == SQLITE_BUSY || stepRc == SQLITE_LOCKED) {
                            HealthWarning = "会话索引繁忙（部分标题可能延迟）";
                        } else if (stepRc != SQLITE_DONE) {
                            HealthWarning = "会话索引查询中断(" + stepRc + ")";
                        }
                        break;
                    }
                }
            } catch (DllNotFoundException) {
                HealthWarning = "系统缺少 winsqlite3，仅按目录扫描日志";
            } catch (Exception ex) {
                Local.LogError("Sessions.QuerySqliteIndex", ex);
                HealthWarning = "会话索引读取降级";
            } finally {
                if (q != IntPtr.Zero) sqlite3_finalize(q);
                if (db != IntPtr.Zero) sqlite3_close(db);
            }
        }

        public SessionPollResult PollWithEvents() {
            DateTime now = _clock.Now;
            // Detect system sleep/hibernate resume via wall-clock jump
            if (_lastPollWallTime != DateTime.MinValue && (now - _lastPollWallTime) > TimeSpan.FromSeconds(45)) {
                ResumeGraceUntil = now.AddSeconds(90);
                _nextDiscover = DateTime.MinValue;
            }
            _lastPollWallTime = now;

            Errors = 0;
            if (now >= _nextDiscover) {
                Discover(now);
                _nextDiscover = now.AddSeconds(10);
            }

            var allEvents = new List<TurnEvent>();
            var entries = _trackers.ToArray();
            for (int i = 0; i < entries.Length; i++) {
                Tail tail = entries[i].Value;
                if (!tail.Read(entries[i].Key)) {
                    Errors++;
                }

                // Detect abnormal host process exit for stuck active sessions (after wake grace period)
                if (tail.Item.State == "运行中"
                    && _processProbe != null
                    && now >= ResumeGraceUntil
                    && tail.Item.LastEvent != DateTime.MinValue
                    && (now - tail.Item.LastEvent) >= TimeSpan.FromSeconds(60)
                    && !_processProbe.IsCodexHostRunning(tail.Item.Source)) {
                    tail.MarkHostProcessExited("未检测到 Codex 进程，可能已异常退出");
                }

                List<TurnEvent> drained = tail.DrainEvents();
                if (drained.Count > 0) allEvents.AddRange(drained);
            }

            DateTime today = now.Date;
            DateTime yesterday = today.AddDays(-1);
            var turns = _trackers.Values
                .Where(t => !t.Ignored
                    && (t.Item.Active
                        || t.Item.State == "状态未知"
                        || (t.Item.LastEvent >= yesterday && t.Item.LastEvent.Date == today)))
                .Select(t => t.Item.Copy())
                .OrderByDescending(t => t.State == "等待确认")
                .ThenByDescending(t => t.Active)
                .ThenByDescending(t => t.State == "状态未知")
                .ThenByDescending(t => t.LastEvent)
                .ToList();

            string warn = HealthWarning;
            if (string.IsNullOrEmpty(warn) && turns.Any(t => t.UnknownEventCount > 0)) {
                warn = "检测到新版未知日志事件，已兼容降级";
            }

            return new SessionPollResult {
                Turns = turns,
                Events = allEvents,
                Accessible = Accessible,
                Errors = Errors,
                HealthWarning = warn,
                ResumeGraceUntil = ResumeGraceUntil
            };
        }

        // Backward-compatible overload
        public List<Turn> Poll() {
            return PollWithEvents().Turns;
        }
    }
}
