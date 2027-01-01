using System;

namespace VisionToolDemo.Vision.External
{
    /// <summary>
    /// 相机掉线自愈策略（纯逻辑，不碰设备，可单测）。
    ///
    /// 现场问题：产线相机被拔线/掉电/被别的软件抢占后，取帧会失败。
    /// 只"重试几次"是没用的——重试还是同一个坏句柄；必须**重新打开设备**。
    /// 但也不能每次取帧都去 Open：抢设备要几百毫秒，还会把刚恢复的相机又打断。
    ///
    /// 规则（与 USB / 海康 / 大恒 三套相机源共用同一实现，避免三个地方各写一套、行为还不一样）：
    ///   1) 连续失败达到阈值（默认 3 次）才认为"真掉线"；
    ///   2) 两次重开之间至少隔 MinIntervalMs（默认 3 秒），避免高频取帧把设备抢崩；
    ///   3) **重开失败不清零失败计数**：只要设备还没活，下一个间隔到期就再试一次，
    ///      直到恢复——原实现重开失败后不再尝试，相机进入永久死态，必须人工去采集页点"连接"。
    ///   4) 重开成功后计数归零，下一次掉线要重新累计到阈值（防抖动一次就重开）。
    /// </summary>
    public sealed class CameraRecovery
    {
        /// <summary>默认认为"真掉线"的连续失败次数</summary>
        public const int DefaultFailThreshold = 3;

        /// <summary>默认两次重开之间的最小间隔（毫秒）</summary>
        public const int DefaultMinIntervalMs = 3000;

        private readonly object _lock = new();
        private long _lastAttemptTick = long.MinValue;

        public CameraRecovery(int failThreshold = DefaultFailThreshold, int minIntervalMs = DefaultMinIntervalMs)
        {
            FailThreshold = Math.Max(1, failThreshold);
            MinIntervalMs = Math.Max(0, minIntervalMs);
        }

        /// <summary>连续失败到几次算真掉线</summary>
        public int FailThreshold { get; }

        /// <summary>两次重开之间的最小间隔（毫秒）</summary>
        public int MinIntervalMs { get; }

        /// <summary>当前连续失败次数（成功一次即归零）</summary>
        public int FailStreak { get; private set; }

        /// <summary>累计尝试重开次数</summary>
        public int ReopenAttempts { get; private set; }

        /// <summary>累计重开成功次数</summary>
        public int ReopenSuccesses { get; private set; }

        /// <summary>最近一次重开的错误文本（成功后清空）</summary>
        public string LastReopenError { get; private set; } = "";

        /// <summary>记一次取帧失败，返回累计次数</summary>
        public int ReportFailure()
        {
            lock (_lock) return ++FailStreak;
        }

        /// <summary>记一次取帧成功：计数归零</summary>
        public void ReportSuccess()
        {
            lock (_lock) FailStreak = 0;
        }

        /// <summary>现在是否应该尝试重开设备</summary>
        public bool ShouldReopen(long nowTick)
        {
            lock (_lock) return ShouldReopenCore(nowTick, false);
        }

        /// <summary>
        /// 申请一次重开机会：拿到（返回 true）就代表这次重开由调用方执行，且时间窗口已被占用，
        /// 其它/后续调用在 MinIntervalMs 内拿不到，不会排队抢设备。
        /// </summary>
        /// <param name="bypassThreshold">
        /// true 用于"设备从来没打开过"的场景（第一次 Open 就失败）：此时失败计数是 0，等阈值永远等不到，
        /// 但按间隔不停重试才符合现场期望（插上相机会自己连上，不用去点按钮）。
        /// </param>
        public bool TryBeginReopen(long nowTick, bool bypassThreshold = false)
        {
            lock (_lock)
            {
                if (!ShouldReopenCore(nowTick, bypassThreshold)) return false;
                _lastAttemptTick = nowTick;
                ReopenAttempts++;
                return true;
            }
        }

        /// <summary>重开结果：成功清零并计数；失败保留失败计数，下一个间隔到期后仍会再试</summary>
        public void RecordReopen(bool opened, string error = null)
        {
            lock (_lock)
            {
                if (opened)
                {
                    FailStreak = 0;
                    ReopenSuccesses++;
                    LastReopenError = "";
                }
                else
                {
                    // 不能让计数掉到阈值以下：否则"重开失败"会被当成"偶尔抖了一下"，再也不会重试
                    if (FailStreak < FailThreshold) FailStreak = FailThreshold;
                    LastReopenError = error ?? "";
                }
            }
        }

        /// <summary>重置全部状态（相机被人工重连/切换时调用）</summary>
        public void Reset()
        {
            lock (_lock)
            {
                FailStreak = 0;
                _lastAttemptTick = long.MinValue;
                LastReopenError = "";
            }
        }

        private bool ShouldReopenCore(long nowTick, bool bypassThreshold)
        {
            if (!bypassThreshold && FailStreak < FailThreshold) return false;
            // _lastAttemptTick 初值用 long.MinValue：从没重开过时不做间隔判断（避免减法溢出）
            if (_lastAttemptTick != long.MinValue && nowTick - _lastAttemptTick < MinIntervalMs) return false;
            return true;
        }

        /// <summary>给 Status 用的一句话（现场看一眼就知道相机在干什么）</summary>
        public string Describe(string name)
        {
            lock (_lock)
            {
                if (ReopenAttempts == 0) return name + "：等待重开";
                string tail = FailStreak >= FailThreshold
                    ? "，重开失败 " + (ReopenAttempts - ReopenSuccesses) + " 次"
                    : "";
                if (ReopenSuccesses > 0) tail += "，已自动恢复 " + ReopenSuccesses + " 次";
                if (!string.IsNullOrEmpty(LastReopenError)) tail += "（" + LastReopenError + "）";
                return name + "：已尝试重开 " + ReopenAttempts + " 次" + tail;
            }
        }
    }
}
