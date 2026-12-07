using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace YeLink
{
    internal sealed class RpcLifecycleGuard
    {
        private const int CompletedLimit = 128;
        private readonly object _gate = new object();
        private readonly object _settingsGate = new object();
        private readonly Dictionary<string, Operation> _operations = new Dictionary<string, Operation>(StringComparer.Ordinal);
        private readonly Queue<string> _completed = new Queue<string>();

        private sealed class Operation
        {
            public string Action;
            public string[] Groups;
            public DateTime StartedUtc;
            public DateTime? CompletedUtc;
            public RpcResponse Result;
        }

        // These groups are also enforced by the UI while the host result is unknown.
        internal static string[] ConflictGroups(string action)
        {
            switch (action)
            {
                case "saveSettings": return new[] { "settings", "credential", "proxy" };
                case "clearCredential":
                case "importSystemCredential":
                case "createBroadband": return new[] { "settings", "credential", "phonebook" };
                case "deleteConnection":
                case "migrateToEnglish":
                case "restoreBackup": return new[] { "settings", "credential", "phonebook", "backup", "proxy" };
                case "resetAppConfig": return new[] { "settings", "credential", "backup", "proxy", "reset" };
                case "fixAutostartPath":
                case "resetBoundAdapterToAuto":
                case "pickProxyClient":
                case "setTheme": return new[] { "settings" };
                case "launchProxyAndSync":
                case "syncProxyNow": return new[] { "settings", "proxy" };
                case "rescueDeadProxy":
                case "cleanMojibake": return new[] { "proxy", "backup" };
                case "ensureDirectNow": return new[] { "proxy" };
                case "createManualBackup": return new[] { "backup" };
                case "dialNow":
                case "switchPppoeNow":
                case "resetAuthLockout":
                case "toggleDaemonPause": return new[] { "dial" };
                case "probeConnectivity": return new[] { "probe" };
                case "createDesktopSyncShortcut": return new[] { "shortcut" };
                default: return new string[0];
            }
        }

        internal RpcResponse Begin(RpcRequest request, string[] groups)
        {
            if (groups.Length == 0) return null;
            if (string.IsNullOrWhiteSpace(request.OperationId))
                request.OperationId = Guid.NewGuid().ToString("N");
            if (request.OperationId.Length > 128)
                return Rejected(request, "操作 ID 无效。");

            lock (_gate)
            {
                Operation existing;
                if (_operations.TryGetValue(request.OperationId, out existing))
                {
                    if (existing.Action != request.Action)
                        return Rejected(request, "操作 ID 已用于另一项指令。");
                    return existing.Result == null
                        ? Pending(request.Id, request.OperationId)
                        : CopyResult(existing.Result, request.Id);
                }

                var operation = new Operation { Action = request.Action, Groups = groups, StartedUtc = DateTime.UtcNow };
                RpcResponse blocked = null;
                foreach (var entry in _operations)
                {
                    if (entry.Value.Result != null || !Array.Exists(groups, group => Array.IndexOf(entry.Value.Groups, group) >= 0))
                        continue;
                    blocked = Pending(request.Id, request.OperationId);
                    blocked.BlockingOperationId = entry.Key;
                    blocked.BlockingOperationAction = entry.Value.Action;
                    blocked.Message = "已有相关操作正在执行。本次指令未执行，请刷新状态后继续。";
                    break;
                }
                _operations.Add(request.OperationId, operation);
                if (blocked != null)
                {
                    // Preserve the rejection on a replay, even if the blocking action has since finished.
                    blocked.OperationStatus = "failed";
                    Complete(request.OperationId, blocked);
                }
                return blocked == null ? null : CopyResult(blocked, request.Id);
            }
        }

        internal RpcResponse Execute(RpcRequest request, string[] groups, Func<RpcResponse> run)
        {
            if (groups.Length == 0) return run();
            RpcResponse result;
            try
            {
                result = Array.IndexOf(groups, "settings") >= 0 ? WithSettings(run) : run();
            }
            catch (Exception error)
            {
                result = new RpcResponse { Ok = false, Message = error.Message };
            }
            result.Id = request.Id;
            result.OperationId = request.OperationId;
            result.Outcome = result.Ok ? "success" : "failed";
            result.OperationStatus = result.Outcome;
            lock (_gate) Complete(request.OperationId, result);
            return CopyResult(result, request.Id);
        }

        private void Complete(string operationId, RpcResponse result)
        {
            var operation = _operations[operationId];
            operation.Result = result;
            operation.CompletedUtc = DateTime.UtcNow;
            _completed.Enqueue(operationId);
            if (_completed.Count > CompletedLimit) _operations.Remove(_completed.Dequeue());
        }

        private RpcResponse WithSettings(Func<RpcResponse> run)
        {
            lock (_settingsGate) return run();
        }

        internal RpcResponse GetStatus(string requestId, string operationId)
        {
            lock (_gate)
            {
                Operation operation;
                if (!string.IsNullOrEmpty(operationId) && _operations.TryGetValue(operationId, out operation))
                {
                    if (operation.Result == null) return Pending(requestId, operationId);
                    var status = CopyResult(operation.Result, requestId);
                    status.Outcome = status.OperationStatus;
                    return status;
                }
            }
            return new RpcResponse
            {
                Id = requestId, OperationId = operationId, Outcome = "unknown", OperationStatus = "unknown",
                Message = "宿主没有此操作的完成记录，请核实当前状态。"
            };
        }

        private static RpcResponse Pending(string requestId, string operationId)
        {
            return new RpcResponse
            {
                Id = requestId, OperationId = operationId, Outcome = "pending", OperationStatus = "pending",
                Message = "操作仍在执行，请稍后刷新状态。"
            };
        }

        private static RpcResponse Rejected(RpcRequest request, string message)
        {
            return new RpcResponse
            {
                Id = request.Id, OperationId = request.OperationId, Outcome = "failed", OperationStatus = "failed",
                Message = message
            };
        }

        private static RpcResponse CopyResult(RpcResponse result, string requestId)
        {
            return new RpcResponse
            {
                Id = requestId, OperationId = result.OperationId, Outcome = result.Outcome,
                OperationStatus = result.OperationStatus, Ok = result.Ok, Message = result.Message,
                BlockingOperationId = result.BlockingOperationId, BlockingOperationAction = result.BlockingOperationAction,
                Snapshot = result.Snapshot, Backups = result.Backups, Probe = result.Probe,
                Text = result.Text, NeedPasswordUser = result.NeedPasswordUser
            };
        }

        internal static void RequireCredentialTarget(string submitted, string current)
        {
            if (string.IsNullOrWhiteSpace(submitted) || !string.Equals(submitted, current, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("宽带连接已发生变化，请重新打开凭据编辑器。");
        }
    }

    internal static class V181StabilityRegression
    {
        internal static bool RunAll()
        {
            return Run("V181_01_OPERATION_ID_DEDUP", Dedup)
                & Run("V181_02_CONFLICT_GROUP_AND_CANCEL_BYPASS", ConflictAndCancel)
                & Run("V181_03_SETTINGS_SIDE_EFFECT_SERIALIZATION", SerialSettings)
                & Run("V181_04_CREDENTIAL_TARGET_BINDING_GUARD", CredentialTarget)
                & Run("V181_05_TRAY_UNKNOWN_RAS_STATE", TrayState);
        }

        private static bool Run(string name, Func<bool> check)
        {
            try
            {
                if (!check()) throw new InvalidOperationException("断言失败");
                Console.WriteLine("PASS " + name);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FAIL " + name + ": " + ex.Message);
                return false;
            }
        }

        private static bool Dedup()
        {
            var guard = new RpcLifecycleGuard();
            var request = new RpcRequest { Id = "first", Action = "createManualBackup", OperationId = "same" };
            var replay = new RpcRequest { Id = "replay", Action = request.Action, OperationId = request.OperationId };
            var groups = RpcLifecycleGuard.ConflictGroups(request.Action);
            int executions = 0;
            if (guard.Begin(request, groups) != null || guard.Begin(replay, groups).Outcome != "pending") return false;
            guard.Execute(request, groups, () => { executions++; return new RpcResponse { Ok = true, Message = "saved" }; });
            var cached = guard.Begin(replay, groups);
            var status = guard.GetStatus("status", request.OperationId);
            return executions == 1 && cached.Id == "replay" && cached.Outcome == "success"
                && status.Id == "status" && status.Message == "saved";
        }

        private static bool ConflictAndCancel()
        {
            var guard = new RpcLifecycleGuard();
            var dial = new RpcRequest { Action = "dialNow", OperationId = "dial" };
            var switchDial = new RpcRequest { Action = "switchPppoeNow", OperationId = "switch" };
            var cancel = new RpcRequest { Action = "disconnectNow" };
            var dialGroups = RpcLifecycleGuard.ConflictGroups(dial.Action);
            var cancelGroups = RpcLifecycleGuard.ConflictGroups(cancel.Action);
            if (guard.Begin(dial, dialGroups) != null) return false;
            var blocked = guard.Begin(switchDial, RpcLifecycleGuard.ConflictGroups(switchDial.Action));
            if (blocked == null || blocked.Outcome != "pending" || blocked.BlockingOperationId != "dial") return false;
            if (guard.Begin(cancel, cancelGroups) != null || !guard.Execute(cancel, cancelGroups, () => new RpcResponse { Ok = true }).Ok)
                return false;
            var failed = guard.Execute(dial, dialGroups, () => { throw new InvalidOperationException("dial failed"); });
            var switchGroups = RpcLifecycleGuard.ConflictGroups(switchDial.Action);
            if (failed.Outcome != "failed" || guard.GetStatus("status", "dial").Message != "dial failed"
                || guard.GetStatus("status", switchDial.OperationId).Outcome != "failed"
                || guard.Begin(switchDial, switchGroups).BlockingOperationId != "dial") return false;
            switchDial.OperationId = "new-switch";
            return guard.Begin(switchDial, switchGroups) == null;
        }

        private static bool SerialSettings()
        {
            var guard = new RpcLifecycleGuard();
            var first = new RpcRequest { Action = "saveSettings", OperationId = "slow" };
            var next = new RpcRequest { Action = "fixAutostartPath", OperationId = "fast" };
            var firstGroups = RpcLifecycleGuard.ConflictGroups(first.Action);
            var nextGroups = RpcLifecycleGuard.ConflictGroups(next.Action);
            string config = "", sideEffect = "";
            using (var configWritten = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                if (guard.Begin(first, firstGroups) != null) return false;
                var slow = Task.Factory.StartNew(() => guard.Execute(first, firstGroups, () =>
                {
                    config = "daemon";
                    configWritten.Set();
                    if (!release.Wait(3000)) throw new TimeoutException();
                    sideEffect = config;
                    return new RpcResponse { Ok = true };
                }));
                bool rejectedWhileBusy;
                try
                {
                    rejectedWhileBusy = configWritten.Wait(3000)
                        && guard.Begin(next, nextGroups).BlockingOperationId == first.OperationId && sideEffect == "";
                }
                finally { release.Set(); }
                if (!slow.Wait(3000) || !slow.Result.Ok || !rejectedWhileBusy) return false;
                next.OperationId = "fast-after-confirmation";
                if (guard.Begin(next, nextGroups) != null) return false;
                var fast = guard.Execute(next, nextGroups, () =>
                {
                    if (sideEffect != "daemon") throw new InvalidOperationException();
                    config = "oneshot";
                    sideEffect = config;
                    return new RpcResponse { Ok = true };
                });
                return fast.Ok && config == "oneshot" && sideEffect == config;
            }
        }

        private static bool CredentialTarget()
        {
            int writes = 0;
            foreach (string target in new[] { null, "", "Other", "broadband" })
            {
                try { RpcLifecycleGuard.RequireCredentialTarget(target, "Broadband"); writes++; }
                catch (InvalidOperationException) { if (target == "broadband") return false; }
            }
            return writes == 1;
        }

        private static bool TrayState()
        {
            var fixture = new AppSnapshot { RasStatus = new RasStatusInfo { QueryFailed = true } };
            string label, tone;
            if (MainForm.GetTrayDialAction(fixture, out label, out tone) != "getSnapshot"
                || label != "重新检测状态" || tone != "warn") return false;
            fixture.IsDialing = true;
            return MainForm.GetTrayDialAction(fixture, out label, out tone) == "disconnectNow" && label == "取消拨号";
        }
    }
}
