// Trae 自动签到 Helper（多账号版）
// - 在 Trae CN 中切换账号后，点“添加当前账号”即可收录；支持批量/每日自动签到
// - 账号 token 使用 Windows DPAPI 加密保存在本机，不打印、不上传
// - 支持 --silent-checkin 静默签到（供计划任务/其它项目调用）
// - 本地 HTTP 控制台：http://127.0.0.1:47823

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace TraeCheckinHelper
{
    internal static class Program
    {
        public const string AppName = "Trae 自动签到";
        public const string TaskName = "TraeCheckinHelper_Daily";
        public const int Port = 47823;
        public const string Version = "1.2.0";

        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TraeCheckinHelper");

        private static readonly object LogLock = new object();
        private static readonly List<string> LogLines = new List<string>();
        private static readonly object CheckLock = new object();
        private static readonly Mutex SingleInstance = new Mutex(true, "Local\\TraeCheckinHelper");
        private static readonly object DeviceLock = new object();
        private static string cachedDeviceId;

        public static Settings CurrentSettings = new Settings();

        [STAThread]
        private static void Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(Path.Combine(DataDir, "imports"));
            CurrentSettings = Settings.Load();

            bool silent = HasArg(args, "--silent-checkin") || HasArg(args, "--checkin");
            if (!silent && !SingleInstance.WaitOne(0))
            {
                if (!HasArg(args, "--no-open")) OpenBrowser();
                return;
            }

            AccountStore.Load();
            TryCaptureCurrent();

            if (silent)
            {
                if (AccountStore.Count == 0)
                {
                    Log("没有可签到账号");
                    Environment.Exit(1);
                    return;
                }
                int failed = CheckAllEnabled("[静默] ");
                Environment.Exit(failed == 0 ? 0 : 1);
                return;
            }

            Log("服务启动，版本 " + Version + "，账号数 " + AccountStore.Count);

            HttpServer server = new HttpServer(Port);
            try
            {
                server.Start();
            }
            catch (Exception ex)
            {
                Log("端口启动失败：" + ex.Message);
                if (!HasArg(args, "--no-open")) OpenBrowser();
                return;
            }

            if (!HasArg(args, "--no-open")) OpenBrowser();

            if (CurrentSettings.AutoCheck)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Thread.Sleep(3000);
                    CheckAllEnabled("[自动] ");
                });

                if (!ScheduledTask.Exists())
                {
                    string err;
                    if (!ScheduledTask.Create(CurrentSettings.Time, out err))
                    {
                        Log("创建每日计划任务失败：" + err);
                    }
                    else
                    {
                        Log("已创建每日计划任务，时间 " + CurrentSettings.Time);
                    }
                }
            }

            Thread.Sleep(Timeout.Infinite);
        }

        private static bool HasArg(string[] args, string name)
        {
            foreach (string a in args)
            {
                if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static void OpenBrowser()
        {
            try { Process.Start("http://127.0.0.1:" + Port + "/"); } catch { }
        }

        // ---------------- 账号收录与签到 ----------------

        public static void TryCaptureCurrent()
        {
            List<TraeAuth> list = TraeAuth.ReadAllCurrent();
            if (list.Count == 0)
            {
                if (AccountStore.Count == 0) Log("未找到可用登录态（请先打开 Trae CN 并登录）");
                return;
            }
            foreach (TraeAuth auth in list)
            {
                try
                {
                    bool added;
                    AccountRecord rec = AccountStore.AddOrUpdate(auth, out added);
                    if (added) Log("已收录账号：" + rec.Label);
                }
                catch (Exception ex)
                {
                    Log("收录账号失败：" + ex.Message);
                }
            }
        }

        public static int CheckAllEnabled(string logPrefix)
        {
            List<AccountRecord> list = AccountStore.Snapshot();
            int failed = 0;
            foreach (AccountRecord rec in list)
            {
                if (!rec.Enabled) continue;
                CheckinResult r = CheckAccount(rec);
                Log(logPrefix + (string.IsNullOrEmpty(rec.Label) ? rec.Id : rec.Label) + "：" + r.Message);
                if (!r.Success) failed++;
            }
            return failed;
        }

        public static CheckinResult CheckAccount(AccountRecord rec)
        {
            lock (CheckLock)
            {
                CheckinResult result = new CheckinResult();

                try { RenewTokenIfNeeded(rec); }
                catch (Exception ex) { Log("[" + NameOf(rec) + "] 自动续期异常：" + ex.Message); }

                TraeAuth auth;
                try
                {
                    auth = AccountStore.Auth(rec);
                }
                catch (Exception ex)
                {
                    result.Message = "令牌解密失败：" + ex.Message;
                    return result;
                }

                try
                {
                    Dictionary<string, object> status = Json.Unwrap(Api.Post("status", auth, "{}"));
                    bool checkedIn = Json.GetBool(status, "checked_in", false)
                        || Json.GetBool(status, "did_checked_in", false);
                    bool enable = Json.GetBool(status, "enable", true);
                    int credits = Json.GetInt(status, "credits", -1);

                    result.Credits = credits;
                    result.Extra = Json.GetInt(status, "extra_credits", -1);
                    result.Enable = enable;
                    result.CheckedIn = checkedIn;
                    SetStatusCache(rec.Id, status);

                    if (checkedIn)
                    {
                        result.Success = true;
                        result.Already = true;
                        result.Message = "今日已签到" + (credits >= 0 ? "，当前积分 " + credits : "");
                        return result;
                    }

                    if (!enable)
                    {
                        result.Success = false;
                        result.Message = "签到当前不可用：" + Json.GetString(status, "message", "enable=false");
                        return result;
                    }

                    Dictionary<string, object> claim = Json.Unwrap(Api.Post("claim", auth, "{}"));
                    int code = Json.GetInt(claim, "code", -1);
                    if (code == 0)
                    {
                        int after = credits;
                        try
                        {
                            Dictionary<string, object> status2 = Json.Unwrap(Api.Post("status", auth, "{}"));
                            after = Json.GetInt(status2, "credits", credits);
                            result.Extra = Json.GetInt(status2, "extra_credits", result.Extra);
                            SetStatusCache(rec.Id, status2);
                        }
                        catch { }

                        result.Success = true;
                        result.CheckedIn = true;
                        result.Credits = after;
                        result.Message = "签到成功" + (after >= 0 ? "，当前积分 " + after : "");
                        AccountStore.SetLastCheck(rec, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        return result;
                    }

                    string claimMessage = Json.GetString(claim, "message", "code=" + code);
                    if (claimMessage.IndexOf("已经签到", StringComparison.Ordinal) >= 0
                        || claimMessage.IndexOf("已签到", StringComparison.Ordinal) >= 0
                        || claimMessage.IndexOf("already", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.Success = true;
                        result.Already = true;
                        result.CheckedIn = true;
                        result.Message = "今日已签到" + (credits >= 0 ? "，当前积分 " + credits : "");
                        return result;
                    }

                    result.Success = false;
                    result.Message = "签到失败：" + claimMessage;
                    return result;
                }
                catch (Exception ex)
                {
                    result.Success = false;
                    result.Message = "签到请求失败：" + ex.Message;
                    return result;
                }
            }
        }

        // ---------------- 令牌自动续期 ----------------

        private static readonly Dictionary<string, DateTime> RenewAttempts = new Dictionary<string, DateTime>();
        private const int RenewCooldownHours = 6;
        private const int SW_MINIMIZE = 6;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private static string NameOf(AccountRecord rec)
        {
            return string.IsNullOrEmpty(rec.Label) ? rec.Id : rec.Label;
        }

        private static bool TakeAttemptSlot(string id)
        {
            lock (RenewAttempts)
            {
                DateTime last;
                if (RenewAttempts.TryGetValue(id, out last) && (DateTime.UtcNow - last).TotalHours < RenewCooldownHours) return false;
                RenewAttempts[id] = DateTime.UtcNow;
                return true;
            }
        }

        // 与 Trae CN 自身的续期判定一致：剩余不足 1 天，或剩余不足生命周期的三分之一
        private static bool InRenewWindow(string token)
        {
            DateTime? exp = TraeAuth.ParseJwtExp(token);
            if (!exp.HasValue) return false;
            double remaining = (exp.Value - DateTime.UtcNow).TotalHours;
            if (remaining <= 0) return false;
            if (remaining <= 26) return true;
            DateTime? iat = TraeAuth.ParseJwtIat(token);
            if (!iat.HasValue) return false;
            double lifetime = (exp.Value - iat.Value).TotalHours;
            return lifetime > 0 && remaining <= lifetime / 3;
        }

        // 返回 0=无需或无法处理，1=已续期，2=尝试失败
        public static int RenewTokenIfNeeded(AccountRecord rec)
        {
            string storage = rec.SourcePath;
            string profilesRoot = Path.Combine(DataDir, "profiles");
            bool profileBased = !string.IsNullOrEmpty(storage)
                && storage.StartsWith(profilesRoot, StringComparison.OrdinalIgnoreCase)
                && File.Exists(storage);

            if (!profileBased)
            {
                try
                {
                    if (InRenewWindow(AccountStore.Auth(rec).Token) && TakeAttemptSlot(rec.Id))
                    {
                        Log("[" + NameOf(rec) + "] 令牌即将过期：请打开 Trae CN 让其自动续期，或用「添加账户」重新登录该账号");
                    }
                }
                catch { }
                return 0;
            }

            TraeAuth current;
            try { current = TraeAuth.ReadFromPath(storage, true); }
            catch (Exception ex)
            {
                Log("[" + NameOf(rec) + "] 读取登录档案失败：" + ex.Message);
                return 2;
            }

            DateTime? exp = TraeAuth.ParseJwtExp(current.Token);
            if (exp.HasValue && exp.Value <= DateTime.UtcNow)
            {
                if (TakeAttemptSlot(rec.Id)) Log("[" + NameOf(rec) + "] 令牌已过期，自动续期需要在应用中重新登录：请用「添加账户」重新登录该账号");
                return 0;
            }

            if (!InRenewWindow(current.Token)) return 0;
            if (!TakeAttemptSlot(rec.Id)) return 0;

            string exe = LoginManager.FindTraeExe();
            if (exe == null)
            {
                Log("[" + NameOf(rec) + "] 未找到 Trae CN 客户端，无法自动续期");
                return 2;
            }

            string profileDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(storage)));
            Log("[" + NameOf(rec) + "] 令牌即将过期，正在通过独立档案自动续期");

            Process proc;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, "--user-data-dir \"" + profileDir + "\"");
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                proc = Process.Start(psi);
            }
            catch (Exception ex)
            {
                Log("[" + NameOf(rec) + "] 启动 Trae CN 失败：" + ex.Message);
                return 2;
            }

            string oldToken = current.Token;
            bool renewed = false;
            DateTime deadline = DateTime.Now.AddSeconds(150);
            while (DateTime.Now < deadline)
            {
                Thread.Sleep(3000);
                try
                {
                    if (proc.HasExited) break;
                    if (proc.MainWindowHandle != IntPtr.Zero) ShowWindow(proc.MainWindowHandle, SW_MINIMIZE);
                }
                catch { }

                try
                {
                    TraeAuth now = TraeAuth.ReadFromPath(storage, true);
                    if (!string.IsNullOrEmpty(now.Token) && now.Token != oldToken)
                    {
                        renewed = true;
                        break;
                    }
                }
                catch { }
            }

            try
            {
                if (!proc.HasExited)
                {
                    ProcessStartInfo kill = new ProcessStartInfo("taskkill.exe", "/PID " + proc.Id + " /T /F");
                    kill.UseShellExecute = false;
                    kill.CreateNoWindow = true;
                    using (Process p = Process.Start(kill)) { p.WaitForExit(5000); }
                }
            }
            catch { }

            if (!renewed)
            {
                Log("[" + NameOf(rec) + "] 自动续期未检测到新令牌，请稍后重试或用「添加账户」重新登录");
                return 2;
            }

            try
            {
                TraeAuth fresh = TraeAuth.ReadFromPath(storage, true);
                bool added;
                AccountStore.AddOrUpdate(fresh, out added);
                ClearStatusCache(rec.Id);
                DateTime? newExp = TraeAuth.ParseJwtExp(fresh.Token);
                Log("[" + NameOf(rec) + "] 令牌已自动续期，新的到期时间 " + (newExp.HasValue ? newExp.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "未知"));
                return 1;
            }
            catch (Exception ex)
            {
                Log("[" + NameOf(rec) + "] 续期后读取登录态失败：" + ex.Message);
                return 2;
            }
        }

        // ---------------- 状态缓存 ----------------

        private sealed class StatusEntry
        {
            public DateTime At;
            public Dictionary<string, object> Value;
        }

        private static readonly Dictionary<string, StatusEntry> StatusCache = new Dictionary<string, StatusEntry>();

        public static Dictionary<string, object> GetStatus(AccountRecord rec, bool force)
        {
            lock (StatusCache)
            {
                StatusEntry entry;
                if (!force && StatusCache.TryGetValue(rec.Id, out entry)
                    && (DateTime.UtcNow - entry.At).TotalSeconds < 40)
                {
                    return entry.Value;
                }
            }

            TraeAuth auth = AccountStore.Auth(rec);
            DateTime? exp = TraeAuth.ParseJwtExp(auth.Token);
            if (exp.HasValue && exp.Value < DateTime.UtcNow)
            {
                throw new Exception("登录已过期，请在 Trae CN 重新登录后重新收录");
            }

            Dictionary<string, object> status = Json.Unwrap(Api.Post("status", auth, "{}"));
            SetStatusCache(rec.Id, status);
            return status;
        }

        private static void SetStatusCache(string id, Dictionary<string, object> status)
        {
            lock (StatusCache)
            {
                StatusEntry entry = new StatusEntry();
                entry.At = DateTime.UtcNow;
                entry.Value = status;
                StatusCache[id] = entry;
            }
        }

        public static void ClearAllStatusCache()
        {
            lock (StatusCache) { StatusCache.Clear(); }
            lock (BalanceCache) { BalanceCache.Clear(); }
        }

        private sealed class BalanceEntry
        {
            public DateTime At;
            public double? Value;
        }

        private static readonly Dictionary<string, BalanceEntry> BalanceCache = new Dictionary<string, BalanceEntry>();

        // 读取账号真实可用积分余额（非签到奖励）
        public static double? GetBalance(AccountRecord rec, bool force)
        {
            lock (BalanceCache)
            {
                BalanceEntry entry;
                if (!force && BalanceCache.TryGetValue(rec.Id, out entry)
                    && (DateTime.UtcNow - entry.At).TotalSeconds < 60)
                {
                    return entry.Value;
                }
            }

            TraeAuth auth = AccountStore.Auth(rec);
            DateTime? exp = TraeAuth.ParseJwtExp(auth.Token);
            if (exp.HasValue && exp.Value < DateTime.UtcNow)
            {
                throw new Exception("登录已过期，请在 Trae CN 重新登录后重新收录");
            }

            Dictionary<string, object> resp = Api.PostUrl(
                "https://api.trae.cn/trae/api/v2/pay/ide_user_ent_usage", auth, "{}");

            double? value = Json.ToDouble(Json.Get(resp, "total_balance"));
            if (!value.HasValue)
            {
                object[] summary = Json.Get(resp, "balance_summary") as object[];
                if (summary != null && summary.Length > 0)
                {
                    value = Json.ToDouble(Json.Get(summary[0], "total_balance"));
                }
            }
            if (value.HasValue) value = Math.Round(value.Value, 2);

            lock (BalanceCache)
            {
                BalanceEntry entry = new BalanceEntry();
                entry.At = DateTime.UtcNow;
                entry.Value = value;
                BalanceCache[rec.Id] = entry;
            }
            return value;
        }

        public static void ClearStatusCache(string id)
        {
            lock (StatusCache) { StatusCache.Remove(id); }
        }

        public static string DeviceId()
        {
            lock (DeviceLock)
            {
                if (cachedDeviceId == null) cachedDeviceId = TraeAuth.FindCurrentDeviceId();
                return cachedDeviceId;
            }
        }

        // ---------------- 账号视图 ----------------

        public static Dictionary<string, object> BuildAccountView(AccountRecord rec, bool force)
        {
            Dictionary<string, object> v = new Dictionary<string, object>();
            string label = string.IsNullOrEmpty(rec.Label) ? ("账号 " + AccountStore.ShortId(rec.Id)) : rec.Label;
            v["id"] = rec.Id;
            v["label"] = label;
            v["shortId"] = rec.Id;
            v["region"] = rec.Region;
            v["enabled"] = rec.Enabled;
            v["lastCheck"] = rec.LastCheck;

            DateTime? exp = null;
            try { exp = TraeAuth.ParseJwtExp(AccountStore.Unprotect(rec.TokenProtected)); }
            catch { }

            bool expired = exp.HasValue && exp.Value < DateTime.UtcNow;
            v["expText"] = exp.HasValue ? exp.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
            v["expired"] = expired;
            v["remainText"] = exp.HasValue ? RemainText(exp.Value) : "";
            v["checkedIn"] = false;
            v["credits"] = null;
            v["extra"] = null;
            v["balance"] = null;
            v["error"] = "";
            v["statusText"] = "正常";

            if (!rec.Enabled)
            {
                v["statusText"] = "已停用";
                return v;
            }
            if (expired)
            {
                v["statusText"] = "登录过期";
                v["error"] = "登录已过期，请在 Trae CN 重新登录后重新收录";
                return v;
            }

            try
            {
                Dictionary<string, object> st = GetStatus(rec, force);
                bool ci = Json.GetBool(st, "checked_in", false) || Json.GetBool(st, "did_checked_in", false);
                v["checkedIn"] = ci;
                v["credits"] = Json.GetInt(st, "credits", -1);
                v["extra"] = Json.GetInt(st, "extra_credits", -1);
                v["statusText"] = "正常";
            }
            catch (Exception ex)
            {
                v["statusText"] = "异常";
                v["error"] = ex.Message;
            }

            // 真实可用积分余额（非签到奖励）
            try
            {
                double? balance = GetBalance(rec, force);
                v["balance"] = balance.HasValue ? (object)balance.Value : null;
            }
            catch { }

            return v;
        }

        private static string RemainText(DateTime expUtc)
        {
            TimeSpan t = expUtc - DateTime.UtcNow;
            if (t.TotalSeconds <= 0) return "已过期";
            int days = (int)t.TotalDays;
            if (days >= 1) return "JWT 剩余 " + days + "天";
            return "JWT 剩余 " + Math.Max(1, (int)t.TotalHours) + "小时";
        }

        public static object BuildState(bool force)
        {
            List<AccountRecord> list = AccountStore.Snapshot();
            Dictionary<string, object>[] views = new Dictionary<string, object>[list.Count];
            Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, delegate(int i)
            {
                try { views[i] = BuildAccountView(list[i], force); }
                catch (Exception ex)
                {
                    Dictionary<string, object> v = new Dictionary<string, object>();
                    v["id"] = list[i].Id;
                    v["label"] = list[i].Label;
                    v["shortId"] = list[i].Id;
                    v["region"] = list[i].Region;
                    v["enabled"] = list[i].Enabled;
                    v["lastCheck"] = list[i].LastCheck;
                    v["expText"] = "";
                    v["expired"] = false;
                    v["remainText"] = "";
                    v["checkedIn"] = false;
                    v["credits"] = null;
                    v["extra"] = null;
                    v["error"] = ex.Message;
                    v["statusText"] = "异常";
                    views[i] = v;
                }
            });

            int checkedCount = 0, enabled = 0, unknown = 0;
            double creditsSum = 0;
            bool creditsKnown = false;
            foreach (Dictionary<string, object> v in views)
            {
                if (v == null) continue;
                bool isEnabled = v["enabled"] is bool && (bool)v["enabled"];
                if (isEnabled) enabled++;
                if (v["checkedIn"] is bool && (bool)v["checkedIn"]) checkedCount++;
                double? bal = Json.ToDouble(v["balance"]);
                if (bal.HasValue)
                {
                    creditsSum += bal.Value;
                    creditsKnown = true;
                }
                else if (isEnabled)
                {
                    unknown++;
                }
            }

            Dictionary<string, object> stats = new Dictionary<string, object>();
            stats["total"] = list.Count;
            stats["checked"] = checkedCount;
            stats["credits"] = creditsKnown ? (object)Math.Round(creditsSum, 2) : 0;
            stats["enabled"] = enabled;
            stats["unknown"] = unknown;

            Dictionary<string, object> schedule = new Dictionary<string, object>();
            schedule["enabled"] = CurrentSettings.AutoCheck;
            schedule["time"] = CurrentSettings.Time;
            schedule["taskExists"] = ScheduledTask.Exists();

            Dictionary<string, object> d = new Dictionary<string, object>();
            d["version"] = Version;
            d["accounts"] = views;
            d["stats"] = stats;
            d["schedule"] = schedule;
            d["logs"] = SnapshotLogs();
            return d;
        }

        // ---------------- 日志 ----------------

        public static void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message;
            lock (LogLock)
            {
                LogLines.Add(line);
                if (LogLines.Count > 300) LogLines.RemoveAt(0);
                try
                {
                    File.AppendAllText(Path.Combine(DataDir, "helper.log"), line + Environment.NewLine, Encoding.UTF8);
                }
                catch { }
            }
        }

        public static string[] SnapshotLogs()
        {
            lock (LogLock) { return LogLines.ToArray(); }
        }

        public static string ExePath()
        {
            return Process.GetCurrentProcess().MainModule.FileName;
        }
    }

    // ---------------- 数据结构 ----------------

    internal sealed class CheckinResult
    {
        public bool Success;
        public bool Already;
        public bool CheckedIn;
        public bool Enable = true;
        public string Message = "";
        public int Credits = -1;
        public int Extra = -1;
    }

    internal sealed class Settings
    {
        public bool AutoCheck = true;
        public string Time = "09:05";
        public string LastCheck = "";

        private static string PathFile
        {
            get { return Path.Combine(Program.DataDir, "settings.ini"); }
        }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(PathFile)) return s;
                foreach (string raw in File.ReadAllLines(PathFile, Encoding.UTF8))
                {
                    int i = raw.IndexOf('=');
                    if (i <= 0) continue;
                    string k = raw.Substring(0, i).Trim();
                    string v = raw.Substring(i + 1).Trim();
                    if (k == "autocheck") s.AutoCheck = v == "1";
                    else if (k == "time" && Regex.IsMatch(v, @"^\d{2}:\d{2}$")) s.Time = v;
                    else if (k == "lastcheck") s.LastCheck = v;
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                string[] lines = new string[]
                {
                    "autocheck=" + (AutoCheck ? "1" : "0"),
                    "time=" + Time,
                    "lastcheck=" + LastCheck
                };
                File.WriteAllLines(PathFile, lines, Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class AccountRecord
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Region { get; set; }
        public string DeviceId { get; set; }
        public string TokenProtected { get; set; }
        public string AddedAt { get; set; }
        public string LastCheck { get; set; }
        public bool Enabled { get; set; }
        public string SourcePath { get; set; }
    }

    internal static class AccountStore
    {
        private static readonly List<AccountRecord> Items = new List<AccountRecord>();
        private static readonly object Gate = new object();

        private static string FilePath
        {
            get { return Path.Combine(Program.DataDir, "accounts.json"); }
        }

        public static int Count
        {
            get { lock (Gate) return Items.Count; }
        }

        public static void Load()
        {
            lock (Gate)
            {
                Items.Clear();
                try
                {
                    if (!File.Exists(FilePath)) return;
                    string text = File.ReadAllText(FilePath, Encoding.UTF8);
                    List<AccountRecord> list = new JavaScriptSerializer().Deserialize<List<AccountRecord>>(text);
                    if (list != null) Items.AddRange(list);
                }
                catch { }
            }
        }

        public static void Save()
        {
            lock (Gate)
            {
                try
                {
                    File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(Items), Encoding.UTF8);
                }
                catch { }
            }
        }

        public static List<AccountRecord> Snapshot()
        {
            lock (Gate) { return new List<AccountRecord>(Items); }
        }

        public static AccountRecord AddOrUpdate(TraeAuth auth, out bool added)
        {
            lock (Gate)
            {
                string id = auth.UserId;
                if (string.IsNullOrEmpty(id)) id = ShortId(Hash(auth.Token));
                AccountRecord rec = Items.Find(delegate(AccountRecord x) { return x.Id == id; });
                added = rec == null;
                if (rec == null)
                {
                    rec = new AccountRecord();
                    rec.Id = id;
                    rec.AddedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    rec.Enabled = true;
                    Items.Add(rec);
                }
                rec.Label = auth.Label;
                rec.Region = auth.Region;
                if (ShouldReplaceToken(rec, auth))
                {
                    rec.DeviceId = auth.DeviceId;
                    rec.TokenProtected = Protect(auth.Token);
                    if (!string.IsNullOrEmpty(auth.SourcePath)) rec.SourcePath = auth.SourcePath;
                }
                Save();
                return rec;
            }
        }

        // 只有新令牌不比已存令牌更早过期时才覆盖，避免被旧档案的过期令牌降级
        private static bool ShouldReplaceToken(AccountRecord rec, TraeAuth auth)
        {
            if (string.IsNullOrEmpty(rec.TokenProtected)) return true;
            DateTime? oldExp;
            try { oldExp = TraeAuth.ParseJwtExp(Unprotect(rec.TokenProtected)); }
            catch { return true; }
            if (!oldExp.HasValue) return true;
            if (!auth.ExpUtc.HasValue) return oldExp.Value <= DateTime.UtcNow;
            return auth.ExpUtc.Value >= oldExp.Value;
        }

        public static AccountRecord Find(string id)
        {
            lock (Gate) { return Items.Find(delegate(AccountRecord x) { return x.Id == id; }); }
        }

        public static void Remove(string id)
        {
            lock (Gate)
            {
                Items.RemoveAll(delegate(AccountRecord x) { return x.Id == id; });
                Save();
            }
        }

        public static void SetEnabled(string id, bool enabled)
        {
            lock (Gate)
            {
                AccountRecord rec = Items.Find(delegate(AccountRecord x) { return x.Id == id; });
                if (rec != null) { rec.Enabled = enabled; Save(); }
            }
        }

        public static void SetLastCheck(AccountRecord rec, string time)
        {
            lock (Gate)
            {
                rec.LastCheck = time;
                Save();
            }
        }

        public static TraeAuth Auth(AccountRecord rec)
        {
            TraeAuth a = new TraeAuth();
            a.Token = Unprotect(rec.TokenProtected);
            a.Region = rec.Region;
            a.DeviceId = string.IsNullOrEmpty(rec.DeviceId) ? Program.DeviceId() : rec.DeviceId;
            return a;
        }

        public static string Protect(string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            byte[] enc = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        public static string Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) throw new Exception("令牌为空");
            byte[] enc = Convert.FromBase64String(b64);
            byte[] data = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }

        public static string Hash(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static string ShortId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "0000";
            if (id.Length <= 8) return id;
            return id.Substring(0, 4) + "…" + id.Substring(id.Length - 4);
        }
    }

    internal sealed class TraeAuth
    {
        public string Token;
        public string Region;
        public string DeviceId;
        public string UserId;
        public string Label;
        public DateTime? ExpUtc;
        public string SourcePath;

        private static readonly byte[] Ure = new byte[]
        {
            82,9,106,213,48,54,165,56,191,64,163,158,129,243,215,251,124,227,57,130,155,47,
            255,135,52,142,67,68,196,222,233,203,84,123,148,50,166,194,35,61,238,76,149,11,
            66,250,195,78,8,46,161,102,40,217,36,178,118,91,162,73,109,139,209,37
        };

        private static readonly byte[] Dre = new byte[]
        {
            31,221,168,51,136,7,199,49,177,18,16,89,39,128,236,95,96,81,127,169,25,181,74,
            13,45,229,122,159,147,201,156,239,160,224,59,77,174,42,245,176,200,235,187,60,
            131,83,153,97,23,43,4,126,186,119,214,38,225,105,20,99,85,33,12,125
        };

        public static TraeAuth ReadCurrent()
        {
            List<TraeAuth> list = ReadAllCurrent();
            if (list.Count == 0) throw new Exception("未找到可用的 Trae 登录态");
            return list[0];
        }

        public static List<TraeAuth> ReadAllCurrent()
        {
            List<TraeAuth> list = new List<TraeAuth>();
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] names = new string[] { "Trae CN", "TRAE SOLO CN" };
            foreach (string name in names)
            {
                string p = Path.Combine(appData, name, "User", "globalStorage", "storage.json");
                if (File.Exists(p)) AddUnique(list, p, true);
            }

            try
            {
                string profiles = Path.Combine(Program.DataDir, "profiles");
                if (Directory.Exists(profiles))
                {
                    foreach (string dir in Directory.GetDirectories(profiles))
                    {
                        string p = Path.Combine(dir, "User", "globalStorage", "storage.json");
                        if (File.Exists(p)) AddUnique(list, p, true);
                    }
                }
            }
            catch { }

            try
            {
                string imports = Path.Combine(Program.DataDir, "imports");
                if (Directory.Exists(imports))
                {
                    foreach (string f in Directory.GetFiles(imports, "*.json"))
                    {
                        AddUnique(list, f, false);
                    }
                }
            }
            catch { }
            return list;
        }

        private static void AddUnique(List<TraeAuth> list, string path, bool local)
        {
            try
            {
                TraeAuth a = ReadFromPath(path, local);
                if (string.IsNullOrEmpty(a.UserId))
                {
                    list.Add(a);
                    return;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    TraeAuth x = list[i];
                    if (x.UserId != a.UserId) continue;
                    // 同一账号存在多份登录态时保留有效期最晚的一份，避免旧档案遮蔽新令牌
                    if (IsFresher(a, x)) list[i] = a;
                    return;
                }
                list.Add(a);
            }
            catch { }
        }

        private static bool IsFresher(TraeAuth candidate, TraeAuth current)
        {
            if (!current.ExpUtc.HasValue) return candidate.ExpUtc.HasValue;
            if (!candidate.ExpUtc.HasValue) return false;
            return candidate.ExpUtc.Value > current.ExpUtc.Value;
        }

        public static TraeAuth ReadFromPath(string path, bool local)
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            Dictionary<string, object> root = Json.Parse(text);
            object encObj = Json.Get(root, "iCubeAuthInfo://icube.cloudide");
            string enc = encObj as string;
            if (string.IsNullOrEmpty(enc)) throw new Exception("storage.json 中没有登录态");

            Dictionary<string, object> auth = Json.Parse(Decrypt(enc));
            string token = Json.GetString(auth, "token", "");
            if (string.IsNullOrEmpty(token)) throw new Exception("登录态中没有 token，请重新登录");

            TraeAuth result = new TraeAuth();
            result.SourcePath = path;
            result.Token = token;
            result.Region = Json.GetString(Json.Get(auth, "userRegion"), "region", "");
            result.UserId = Json.GetString(auth, "userId", "");
            result.Label = Json.GetString(Json.Get(auth, "account"), "username", "");
            result.ExpUtc = ParseJwtExp(token);

            if (string.IsNullOrEmpty(result.UserId))
            {
                result.UserId = JwtUserId(token);
            }
            if (string.IsNullOrEmpty(result.Label))
            {
                result.Label = "账号 " + AccountStore.ShortId(result.UserId);
            }

            if (local)
            {
                string global = Path.GetDirectoryName(path);
                string user = Path.GetDirectoryName(global);
                string appDir = Path.GetDirectoryName(user);
                result.DeviceId = FindDeviceId(appDir);
            }
            else
            {
                result.DeviceId = Program.DeviceId();
            }
            return result;
        }

        public static string FindCurrentStorage()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] names = new string[] { "Trae CN", "TRAE SOLO CN" };
            foreach (string name in names)
            {
                string p = Path.Combine(appData, name, "User", "globalStorage", "storage.json");
                if (File.Exists(p)) return p;
            }
            return null;
        }

        public static string FindCurrentDeviceId()
        {
            string path = FindCurrentStorage();
            if (path == null) return "";
            string global = Path.GetDirectoryName(path);
            string user = Path.GetDirectoryName(global);
            string appDir = Path.GetDirectoryName(user);
            return FindDeviceId(appDir);
        }

        private static string Decrypt(string b64)
        {
            byte[] t = Convert.FromBase64String(b64);
            byte[] key = new byte[32];
            Array.Copy(t, 6, key, 0, 32);

            byte[] sha;
            using (SHA512 s = SHA512.Create()) { sha = s.ComputeHash(key); }

            byte[] xor = new byte[64];
            for (int i = 0; i < 64; i++) xor[i] = (byte)(Ure[i] ^ Dre[i]);

            byte[] comb = new byte[128];
            Array.Copy(sha, 0, comb, 0, 64);
            Array.Copy(xor, 0, comb, 64, 64);

            byte[] h;
            using (SHA512 s = SHA512.Create()) { h = s.ComputeHash(comb); }

            byte[] aesKey = new byte[16];
            byte[] iv = new byte[16];
            Array.Copy(h, 0, aesKey, 0, 16);
            Array.Copy(h, 16, iv, 0, 16);

            byte[] plain;
            using (Aes aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = aesKey;
                aes.IV = iv;
                using (ICryptoTransform dec = aes.CreateDecryptor())
                {
                    plain = dec.TransformFinalBlock(t, 38, t.Length - 38);
                }
            }

            return Encoding.UTF8.GetString(plain, 64, plain.Length - 64);
        }

        public static DateTime? ParseJwtExp(string token)
        {
            return ParseJwtTime(token, "exp");
        }

        public static DateTime? ParseJwtIat(string token)
        {
            return ParseJwtTime(token, "iat");
        }

        private static DateTime? ParseJwtTime(string token, string claim)
        {
            try
            {
                Dictionary<string, object> payload = JwtPayload(token);
                object value = Json.Get(payload, claim);
                if (value == null) return null;
                long seconds = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
            }
            catch
            {
                return null;
            }
        }

        private static string JwtUserId(string token)
        {
            try
            {
                Dictionary<string, object> payload = JwtPayload(token);
                Dictionary<string, object> data = Json.Get(payload, "data") as Dictionary<string, object>;
                string id = Json.GetString(data, "user_id", "");
                if (!string.IsNullOrEmpty(id)) return id;
                return Json.GetString(payload, "sub", "");
            }
            catch
            {
                return "";
            }
        }

        private static Dictionary<string, object> JwtPayload(string token)
        {
            string[] parts = token.Split('.');
            if (parts.Length < 2) throw new Exception("不是有效的 JWT");
            string p = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = p.Length % 4;
            if (mod == 2) p += "==";
            else if (mod == 3) p += "=";
            return Json.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(p)));
        }

        private static string FindDeviceId(string appDir)
        {
            try
            {
                string cfg = Path.Combine(appDir, "ahanet", "tt_net_config.config");
                if (File.Exists(cfg))
                {
                    Match m = Regex.Match(File.ReadAllText(cfg), "device_id&#\\*(\\d+)");
                    if (m.Success) return m.Groups[1].Value;
                }
            }
            catch { }

            try
            {
                string logsDir = Path.Combine(appDir, "logs");
                if (Directory.Exists(logsDir))
                {
                    string[] files = Directory.GetFiles(logsDir, "main.log", SearchOption.AllDirectories);
                    Array.Sort(files, delegate(string a, string b)
                    {
                        return File.GetLastWriteTime(b).CompareTo(File.GetLastWriteTime(a));
                    });
                    int n = Math.Min(5, files.Length);
                    for (int i = 0; i < n; i++)
                    {
                        try
                        {
                            Match m = Regex.Match(File.ReadAllText(files[i]), "\\[ICDRS\\].*?did: (\\d+)");
                            if (m.Success) return m.Groups[1].Value;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return "";
        }
    }

    // ---------------- HTTP API ----------------

    internal static class Api
    {
        public const string BaseUrl = "https://api.trae.cn/trae/api/v2/ug/checkin_credits/";

        public static Dictionary<string, object> Post(string action, TraeAuth auth, string body)
        {
            return PostUrl(BaseUrl + action, auth, body);
        }

        public static Dictionary<string, object> PostUrl(string url, TraeAuth auth, string body)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Accept = "application/json";
            req.Timeout = 25000;
            req.ReadWriteTimeout = 25000;
            req.KeepAlive = false;
            req.Headers["Authorization"] = "Cloud-IDE-JWT " + auth.Token;
            if (!string.IsNullOrEmpty(auth.Region)) req.Headers["X-User-Region"] = auth.Region;
            if (!string.IsNullOrEmpty(auth.DeviceId)) req.Headers["x-device-id"] = auth.DeviceId;

            byte[] data = Encoding.UTF8.GetBytes(body);
            req.ContentLength = data.Length;
            using (Stream s = req.GetRequestStream()) { s.Write(data, 0, data.Length); }

            string responseText;
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    responseText = reader.ReadToEnd();
                }
            }
            catch (WebException we)
            {
                string detail = "";
                if (we.Response != null)
                {
                    try
                    {
                        using (StreamReader reader = new StreamReader(we.Response.GetResponseStream(), Encoding.UTF8))
                        {
                            detail = reader.ReadToEnd();
                        }
                    }
                    catch { }
                }
                throw new Exception("HTTP 异常 " + detail + (detail.Length == 0 ? we.Message : ""));
            }

            return Json.Parse(responseText);
        }
    }

    // ---------------- JSON 工具 ----------------

    internal static class Json
    {
        public static Dictionary<string, object> Parse(string text)
        {
            object o = new JavaScriptSerializer().DeserializeObject(text);
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) throw new Exception("响应不是 JSON 对象");
            return d;
        }

        public static object Get(object dictObj, string key)
        {
            Dictionary<string, object> d = dictObj as Dictionary<string, object>;
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        public static string GetString(object dictObj, string key, string def)
        {
            object v = Get(dictObj, key);
            if (v == null) return def;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static bool GetBool(object dictObj, string key, bool def)
        {
            object v = Get(dictObj, key);
            if (v is bool) return (bool)v;
            if (v != null)
            {
                string s = Convert.ToString(v, CultureInfo.InvariantCulture);
                if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
                if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return def;
        }

        public static double? ToDouble(object v)
        {
            if (v == null) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        public static int GetInt(object dictObj, string key, int def)
        {
            object v = Get(dictObj, key);
            if (v == null) return def;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
            catch { return def; }
        }

        public static Dictionary<string, object> Unwrap(Dictionary<string, object> resp)
        {
            if (resp == null) return new Dictionary<string, object>();
            if (!resp.ContainsKey("checked_in"))
            {
                Dictionary<string, object> data = Get(resp, "data") as Dictionary<string, object>;
                if (data != null && data.ContainsKey("checked_in")) return data;
            }
            return resp;
        }

        public static string Serialize(object o)
        {
            return new JavaScriptSerializer().Serialize(o);
        }
    }

    // ---------------- 本地 HTTP 服务 ----------------

    internal sealed class HttpServer
    {
        private readonly int port;
        private TcpListener listener;

        public HttpServer(int port) { this.port = port; }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Start();
        }

        private void AcceptLoop()
        {
            while (true)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch
                {
                    break;
                }
            }
        }

        private void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 10000;
                    StreamReader reader = new StreamReader(stream, Encoding.UTF8);

                    string requestLine = reader.ReadLine();
                    if (string.IsNullOrEmpty(requestLine)) return;

                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0];
                    string path = parts[1];
                    int q = path.IndexOf('?');
                    if (q >= 0) path = path.Substring(0, q);

                    int contentLength = 0;
                    string header;
                    while (!string.IsNullOrEmpty(header = reader.ReadLine()))
                    {
                        int c = header.IndexOf(':');
                        if (c > 0)
                        {
                            string name = header.Substring(0, c).Trim();
                            string value = header.Substring(c + 1).Trim();
                            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                            {
                                int.TryParse(value, out contentLength);
                            }
                        }
                    }

                    string body = "";
                    if (contentLength > 0)
                    {
                        char[] buf = new char[contentLength];
                        int read = 0;
                        while (read < contentLength)
                        {
                            int n = reader.Read(buf, read, contentLength - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        body = new string(buf, 0, read);
                    }

                    Route(method, path, body, stream);
                }
            }
            catch
            {
                // 单个连接异常不影响服务
            }
        }

        private void Route(string method, string path, string body, NetworkStream stream)
        {
            if (method == "GET" && (path == "/" || path == "/index.html"))
            {
                Write(stream, "text/html; charset=utf-8", Ui.Html);
                return;
            }
            if (method == "GET" && path == "/styles.css")
            {
                Write(stream, "text/css; charset=utf-8", Ui.Css);
                return;
            }
            if (method == "GET" && path == "/app.js")
            {
                Write(stream, "application/javascript; charset=utf-8", Ui.Js);
                return;
            }
            if (method == "GET" && path == "/api/state")
            {
                WriteJson(stream, Program.BuildState(false));
                return;
            }
            if (method == "POST" && path == "/api/refresh-points")
            {
                Program.ClearAllStatusCache();
                WriteJson(stream, Program.BuildState(true));
                return;
            }
            if (method == "POST" && path == "/api/capture")
            {
                try
                {
                    List<TraeAuth> list = TraeAuth.ReadAllCurrent();
                    if (list.Count == 0) throw new Exception("未找到可用的 Trae 登录态，请先在 Trae CN 登录");

                    List<string> addedNames = new List<string>();
                    List<string> updatedNames = new List<string>();
                    foreach (TraeAuth auth in list)
                    {
                        bool added;
                        AccountRecord rec = AccountStore.AddOrUpdate(auth, out added);
                        Program.ClearStatusCache(rec.Id);
                        if (added) addedNames.Add(rec.Label); else updatedNames.Add(rec.Label);
                    }
                    Program.Log("账号同步完成：新增 " + addedNames.Count + "，更新 " + updatedNames.Count);

                    string message;
                    if (addedNames.Count > 0 && updatedNames.Count > 0)
                        message = "新增：" + string.Join("、", addedNames.ToArray()) + "；更新：" + string.Join("、", updatedNames.ToArray());
                    else if (addedNames.Count > 0)
                        message = "已添加：" + string.Join("、", addedNames.ToArray());
                    else
                        message = "已更新：" + string.Join("、", updatedNames.ToArray());

                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["ok"] = true;
                    d["message"] = message;
                    d["count"] = list.Count;
                    WriteJson(stream, d);
                }
                catch (Exception ex)
                {
                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["ok"] = false;
                    d["message"] = "添加失败：" + ex.Message;
                    WriteJson(stream, d);
                }
                return;
            }
            if (method == "POST" && path == "/api/checkin-all")
            {
                List<Dictionary<string, object>> results = new List<Dictionary<string, object>>();
                List<AccountRecord> list = AccountStore.Snapshot();
                foreach (AccountRecord rec in list)
                {
                    if (!rec.Enabled) continue;
                    CheckinResult r = Program.CheckAccount(rec);
                    Program.Log("[手动] " + rec.Label + "：" + r.Message);
                    Dictionary<string, object> item = new Dictionary<string, object>();
                    item["id"] = rec.Id;
                    item["label"] = rec.Label;
                    item["ok"] = r.Success;
                    item["message"] = r.Message;
                    item["credits"] = r.Credits;
                    results.Add(item);
                }
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["ok"] = true;
                d["message"] = "已处理 " + results.Count + " 个账号";
                d["results"] = results;
                WriteJson(stream, d);
                return;
            }

            if (method == "POST" && path == "/api/login/start")
            {
                WriteJson(stream, LoginManager.Start());
                return;
            }
            if (method == "GET" && path == "/api/login/status")
            {
                WriteJson(stream, LoginManager.State());
                return;
            }
            if (method == "POST" && path == "/api/login/cancel")
            {
                LoginManager.Cancel();
                WriteJson(stream, new Dictionary<string, object> { { "ok", true } });
                return;
            }

            string[] seg = path.Trim('/').Split('/');
            if (seg.Length >= 3 && seg[0] == "api" && seg[1] == "accounts")
            {
                string id = seg[2];

                if (method == "DELETE" && seg.Length == 3)
                {
                    AccountStore.Remove(id);
                    Program.ClearStatusCache(id);
                    Program.Log("已删除账号：" + id);
                    WriteJson(stream, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (seg.Length >= 4)
                {
                    string action = seg[3];
                    AccountRecord rec = AccountStore.Find(id);

                    if (method == "POST" && action == "checkin")
                    {
                        if (rec == null)
                        {
                            WriteJson(stream, new Dictionary<string, object> { { "ok", false }, { "message", "账号不存在" } });
                            return;
                        }
                        CheckinResult r = Program.CheckAccount(rec);
                        Program.Log("[手动] " + rec.Label + "：" + r.Message);
                        Dictionary<string, object> d = new Dictionary<string, object>();
                        d["ok"] = r.Success;
                        d["message"] = r.Message;
                        d["already"] = r.Already;
                        d["credits"] = r.Credits;
                        d["extra"] = r.Extra;
                        WriteJson(stream, d);
                        return;
                    }

                    if (method == "POST" && action == "toggle")
                    {
                        Dictionary<string, object> req = null;
                        try { req = Json.Parse(body); } catch { }
                        bool enabled = Json.GetBool(req, "enabled", true);
                        AccountStore.SetEnabled(id, enabled);
                        Program.ClearStatusCache(id);
                        WriteJson(stream, new Dictionary<string, object> { { "ok", true }, { "enabled", enabled } });
                        return;
                    }
                }
            }

            if (method == "POST" && path == "/api/schedule")
            {
                Dictionary<string, object> req = null;
                try { req = Json.Parse(body); } catch { }
                bool enabled = Json.GetBool(req, "enabled", Program.CurrentSettings.AutoCheck);
                string time = Json.GetString(req, "time", Program.CurrentSettings.Time);
                if (!Regex.IsMatch(time, @"^([01]\d|2[0-3]):[0-5]\d$")) time = Program.CurrentSettings.Time;

                Program.CurrentSettings.AutoCheck = enabled;
                Program.CurrentSettings.Time = time;
                Program.CurrentSettings.Save();

                string err = "";
                bool ok = true;
                if (enabled)
                {
                    ok = ScheduledTask.Create(time, out err);
                    if (ok) Program.Log("自动签到已启用，时间 " + time);
                }
                else
                {
                    ScheduledTask.Delete(out err);
                    Program.Log("自动签到已关闭");
                }

                Dictionary<string, object> d = new Dictionary<string, object>();
                d["ok"] = ok;
                d["message"] = ok ? (enabled ? "已保存，每天 " + time + " 自动签到全部账号" : "已关闭自动签到") : err;
                d["taskExists"] = ScheduledTask.Exists();
                WriteJson(stream, d);
                return;
            }

            if (method == "POST" && path == "/api/quit")
            {
                LoginManager.Cancel();
                WriteJson(stream, new Dictionary<string, object> { { "ok", true } });
                Program.Log("服务已退出");
                Thread.Sleep(150);
                Environment.Exit(0);
            }

            Write(stream, "text/plain; charset=utf-8", "Not Found", 404);
        }

        private static void WriteJson(NetworkStream stream, object data)
        {
            Write(stream, "application/json; charset=utf-8", Json.Serialize(data));
        }

        private static void Write(NetworkStream stream, string contentType, string body, int statusCode)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string head = string.Format(
                "HTTP/1.1 {0} {1}\r\nContent-Type: {2}\r\nContent-Length: {3}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n",
                statusCode,
                statusCode == 200 ? "OK" : "Error",
                contentType,
                payload.Length);
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        private static void Write(NetworkStream stream, string contentType, string body)
        {
            Write(stream, contentType, body, 200);
        }
    }

    // ---------------- Windows 计划任务 ----------------

    internal static class ScheduledTask
    {
        public static bool Exists()
        {
            return Run("schtasks.exe", "/Query /TN \"" + Program.TaskName + "\"", 15000).ExitCode == 0;
        }

        public static bool Create(string time, out string error)
        {
            string exe = Program.ExePath();
            string action = "\"" + exe + "\" --silent-checkin";
            string args = "/Create /F /TN \"" + Program.TaskName + "\" /TR \"" +
                          action.Replace("\"", "\\\"") + "\" /SC DAILY /ST " + time;
            Result r = Run("schtasks.exe", args, 20000);
            error = r.ExitCode == 0 ? "" : (r.Output.Trim().Length > 0 ? r.Output.Trim() : "schtasks 退出码 " + r.ExitCode);
            return r.ExitCode == 0;
        }

        public static bool Delete(out string error)
        {
            Result r = Run("schtasks.exe", "/Delete /F /TN \"" + Program.TaskName + "\"", 15000);
            error = r.ExitCode == 0 ? "" : r.Output.Trim();
            return r.ExitCode == 0;
        }

        private sealed class Result
        {
            public int ExitCode;
            public string Output = "";
        }

        private static Result Run(string file, string args, int timeoutMs)
        {
            Result result = new Result();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    result.Output = stdout + stderr;
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        result.ExitCode = -1;
                        result.Output = "执行超时";
                    }
                    else
                    {
                        result.ExitCode = p.ExitCode;
                    }
                }
            }
            catch (Exception ex)
            {
                result.ExitCode = -1;
                result.Output = ex.Message;
            }
            return result;
        }
    }

    // ---------------- 独立档案登录 ----------------

    internal static class LoginManager
    {
        private static readonly object Gate = new object();
        private static bool active;
        private static string status = "idle";
        private static string message = "";
        private static string profileDir = "";
        private static Process traeProcess;
        private static DateTime startedAt;

        public static object State()
        {
            lock (Gate)
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["active"] = active;
                d["status"] = status;
                d["message"] = message;
                d["profile"] = profileDir;
                if (active) d["elapsed"] = (int)(DateTime.Now - startedAt).TotalSeconds;
                return d;
            }
        }

        public static object Start()
        {
            lock (Gate)
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                if (active)
                {
                    d["ok"] = true;
                    d["message"] = "登录窗口已经在等待中";
                    return d;
                }

                string exe = FindTraeExe();
                if (exe == null)
                {
                    d["ok"] = false;
                    d["message"] = "未找到 Trae CN 客户端";
                    return d;
                }

                try
                {
                    string baseDir = Path.Combine(Program.DataDir, "profiles");
                    Directory.CreateDirectory(baseDir);
                    profileDir = Path.Combine(baseDir, DateTime.Now.ToString("yyyyMMddHHmmss"));
                    Directory.CreateDirectory(profileDir);

                    ProcessStartInfo psi = new ProcessStartInfo(exe, "--user-data-dir \"" + profileDir + "\"");
                    psi.UseShellExecute = false;
                    psi.WorkingDirectory = Path.GetDirectoryName(exe);
                    traeProcess = Process.Start(psi);

                    active = true;
                    status = "waiting";
                    message = "已打开 Trae 登录窗口，请完成登录";
                    startedAt = DateTime.Now;

                    Thread t = new Thread(Watch);
                    t.IsBackground = true;
                    t.Start();

                    Program.Log("已打开独立登录窗口：" + profileDir);
                    d["ok"] = true;
                    d["message"] = message;
                    return d;
                }
                catch (Exception ex)
                {
                    active = false;
                    status = "error";
                    message = "打开登录窗口失败：" + ex.Message;
                    d["ok"] = false;
                    d["message"] = message;
                    return d;
                }
            }
        }

        public static void Cancel()
        {
            bool wasActive;
            lock (Gate)
            {
                wasActive = active;
                active = false;
                if (status == "waiting")
                {
                    status = "idle";
                    message = "已取消登录";
                }
            }
            if (wasActive) CloseTrae();
        }

        private static void Watch()
        {
            DateTime deadline = DateTime.Now.AddMinutes(10);
            string storage = Path.Combine(profileDir, "User", "globalStorage", "storage.json");

            while (DateTime.Now < deadline)
            {
                Thread.Sleep(2000);

                lock (Gate) { if (!active) return; }

                if (traeProcess != null && traeProcess.HasExited)
                {
                    lock (Gate)
                    {
                        active = false;
                        status = "error";
                        message = "登录窗口已关闭，账号未收录";
                    }
                    return;
                }

                if (!File.Exists(storage)) continue;

                try
                {
                    TraeAuth auth = TraeAuth.ReadFromPath(storage, true);
                    if (auth == null || string.IsNullOrEmpty(auth.Token)) continue;

                    bool added;
                    AccountRecord rec = AccountStore.AddOrUpdate(auth, out added);
                    Program.ClearStatusCache(rec.Id);
                    Program.Log((added ? "登录并收录账号：" : "登录并更新账号：") + rec.Label);

                    lock (Gate)
                    {
                        active = false;
                        status = "success";
                        message = (added ? "已添加账号：" : "已更新账号：") + rec.Label;
                    }
                    CloseTrae();
                    return;
                }
                catch
                {
                    // 登录尚未完成，storage.json 暂时不包含有效登录态
                }
            }

            lock (Gate)
            {
                if (!active) return;
                active = false;
                status = "error";
                message = "登录超时（10 分钟），请重试";
            }
            CloseTrae();
        }

        private static void CloseTrae()
        {
            try
            {
                if (traeProcess != null && !traeProcess.HasExited)
                {
                    ProcessStartInfo psi = new ProcessStartInfo("taskkill.exe",
                        "/PID " + traeProcess.Id + " /T /F");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    using (Process p = Process.Start(psi)) { p.WaitForExit(5000); }
                }
            }
            catch { }
        }

        public static string FindTraeExe()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("Trae CN"))
                {
                    try
                    {
                        string path = p.MainModule.FileName;
                        if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
                    }
                    catch { }
                }
            }
            catch { }

            string[] candidates = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Trae CN", "Trae CN.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Trae CN", "Trae CN.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Trae CN", "Trae CN.exe")
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }
    }

    // ---------------- 网页界面 ----------------

    internal static class Ui
    {
        public const string Html = @"<!doctype html>
<html lang=""zh-CN"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1"">
<title>Trae 自动签到</title>
<link rel=""stylesheet"" href=""/styles.css"">
</head>
<body>
<div class=""wrap"">
  <header class=""top"">
    <div class=""brand""><div class=""logo"">T</div><div><h1>Trae 自动签到</h1><p>多账号 · 本地运行 · 只读取本机登录态</p></div></div>
    <div class=""tools"">
      <span id=""conn"" class=""pill"">连接中</span>
      <button id=""refresh"" class=""ghost"">刷新积分</button>
      <button id=""sync"" class=""ghost"">同步当前账号</button>
      <button id=""checkall"">全部签到</button>
      <button id=""addlogin"" class=""primary"">添加账户</button>
    </div>
  </header>

  <div id=""login-banner"" class=""banner hidden""><span class=""spinner""></span><span id=""login-msg"">正在等待 Trae 登录…</span><button id=""login-cancel"" class=""link"">取消</button></div>

  <section class=""stats"">
    <div class=""stat""><span>账户总数</span><strong id=""st-total"">0</strong></div>
    <div class=""stat""><span>今日已签到</span><strong id=""st-checked"">0</strong></div>
    <div class=""stat highlight""><span>总可用积分</span><strong id=""st-credits"">0</strong><small id=""st-credits-note"" class=""stat-note""></small></div>
    <div class=""stat""><span>已启用</span><strong id=""st-enabled"">0</strong></div>
  </section>

  <main>
    <section class=""card"">
      <div class=""card-head""><h2>账户列表</h2><span id=""count"" class=""muted""></span></div>
      <div class=""table-wrap"">
        <table>
          <thead><tr><th>账户</th><th>状态</th><th>今日签到</th><th>总可用积分</th><th>启用</th><th>操作</th></tr></thead>
          <tbody id=""rows""></tbody>
        </table>
      </div>
      <p class=""hint"">添加账户：点击后会在独立档案中打开一个 Trae 登录窗口，不影响当前正在使用的账号；登录完成后自动收录。也可把其它安装/其它机器上的 storage.json 放进 <code>%LOCALAPPDATA%\TraeCheckinHelper\imports</code> 后重启工具批量导入。</p>
    </section>

    <section class=""card"">
      <div class=""card-head""><h2>每日自动签到</h2>
        <label class=""switch""><input id=""auto"" type=""checkbox""><span></span></label>
      </div>
      <div class=""schedule"">
        <label for=""time"">执行时间</label>
        <input id=""time"" type=""time"" value=""09:05"">
        <button id=""save"">保存</button>
      </div>
      <p class=""hint"">通过 Windows 计划任务每天为所有已启用账号签到；电脑需在计划时间开机，或重新打开本工具补签。</p>
    </section>

    <section class=""card"">
      <div class=""card-head""><h2>最近日志</h2></div>
      <pre id=""logs""></pre>
    </section>
  </main>

  <footer><span>TraeCheckinHelper v<span id=""ver"">1.2.0</span> · 127.0.0.1</span><button id=""quit"" class=""link"">退出后台</button></footer>
</div>
<script src=""/app.js""></script>
</body>
</html>";

        public const string Css = @":root{--bg:#f4f6f8;--card:#fff;--text:#1f2933;--muted:#6b7785;--line:#e4e9ee;--accent:#16a34a;--accent-dark:#11833c;--warn:#f59e0b;--err:#dc2626}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--text);font-family:'Microsoft YaHei UI','PingFang SC',system-ui,sans-serif}
.wrap{max-width:1080px;margin:0 auto;padding:26px 20px 40px}
.top{display:flex;align-items:center;justify-content:space-between;gap:16px;margin-bottom:18px;flex-wrap:wrap}
.brand{display:flex;gap:12px;align-items:center}
.logo{width:42px;height:42px;border-radius:12px;background:linear-gradient(135deg,#16a34a,#0ea5e9);color:#fff;font-weight:700;font-size:20px;display:flex;align-items:center;justify-content:center}
h1{margin:0;font-size:19px}
.brand p{margin:2px 0 0;color:var(--muted);font-size:12px}
.tools{display:flex;align-items:center;gap:8px;flex-wrap:wrap}
.pill{font-size:12px;color:var(--muted);background:#e9eef2;padding:5px 10px;border-radius:999px}
button{font:inherit;border:1px solid var(--line);background:#f8fafb;color:var(--text);padding:8px 14px;border-radius:9px;cursor:pointer}
button:hover{border-color:#cfd8e0}
button.primary{background:var(--accent);border-color:var(--accent);color:#fff;font-weight:600}
button.primary:hover{background:var(--accent-dark)}
button.ghost{background:#fff;border-color:#bfe3cb;color:#11833c}
button:disabled{opacity:.55;cursor:default}
.stats{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin-bottom:14px}
.stat{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:14px 16px}
.stat span{display:block;font-size:12px;color:var(--muted);margin-bottom:6px}
.stat strong{font-size:22px}
.stat.highlight{background:linear-gradient(180deg,#f2fbf5,#e9f7ee);border-color:#bfe3cb}
.stat.highlight strong{color:#11833c;font-size:26px}
.stat-note{display:block;margin-top:6px;font-size:11px;color:var(--muted)}
.num small{display:block;font-size:11px;color:var(--muted);font-weight:400;margin-top:2px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:16px 18px;margin-bottom:14px;box-shadow:0 1px 2px rgba(16,24,40,.04)}
.card-head{display:flex;align-items:center;justify-content:space-between;margin-bottom:12px}
h2{margin:0;font-size:15px}
.muted{color:var(--muted);font-size:12px}
.table-wrap{overflow:auto}
table{width:100%;border-collapse:collapse}
th,td{text-align:left;padding:12px 10px;border-bottom:1px solid var(--line);font-size:13px;vertical-align:middle}
th{color:var(--muted);font-weight:500;font-size:12px;background:#fafbfc}
tbody tr:hover{background:#fafcfd}
.acct{display:flex;align-items:center;gap:10px}
.avatar{width:36px;height:36px;border-radius:10px;color:#fff;display:flex;align-items:center;justify-content:center;font-weight:700;font-size:15px;flex:0 0 auto}
.acct strong{display:block;font-size:13px;margin-bottom:2px}
.acct small{display:block;color:var(--muted);font-size:11px;line-height:1.5}
.dot{display:inline-flex;align-items:center;gap:6px;font-size:12px;color:var(--muted)}
.dot:before{content:'';width:7px;height:7px;border-radius:50%;background:#9aa5b1}
.dot.ok:before{background:var(--accent)}
.dot.bad:before{background:var(--err)}
.badge{display:inline-block;font-size:12px;padding:3px 9px;border-radius:999px;background:#eef2f6;color:var(--muted)}
.badge.done{background:#e7f7ed;color:var(--accent-dark)}
.badge.pending{background:#fff7e6;color:#b45309}
.badge.na{background:#eef2f6;color:var(--muted)}
.num{font-weight:600}
.ops{display:flex;gap:6px;white-space:nowrap}
.ops button{padding:5px 10px;font-size:12px}
.ops button.danger{color:#b91c1c;border-color:#f3c6c6;background:#fff}
.switch{position:relative;width:44px;height:24px;display:inline-block}
.switch input{display:none}
.switch span{position:absolute;inset:0;background:#d7dee5;border-radius:999px;transition:.18s}
.switch span:after{content:'';position:absolute;width:18px;height:18px;left:3px;top:3px;background:#fff;border-radius:50%;transition:.18s;box-shadow:0 1px 2px rgba(0,0,0,.2)}
.switch input:checked+span{background:var(--accent)}
.switch input:checked+span:after{transform:translateX(20px)}
.schedule{display:flex;align-items:center;gap:10px}
.schedule label{font-size:13px;color:var(--muted)}
input[type=time]{font:inherit;padding:7px 10px;border:1px solid var(--line);border-radius:8px;background:#fff}
.hint{margin:12px 0 0;font-size:12px;color:var(--muted);line-height:1.7}
pre#logs{margin:0;max-height:220px;overflow:auto;background:#0f172a;color:#cbd5e1;border-radius:10px;padding:12px;font-size:12px;line-height:1.7;white-space:pre-wrap;word-break:break-all}
.empty{text-align:center;color:var(--muted);padding:28px}
footer{display:flex;justify-content:space-between;align-items:center;color:var(--muted);font-size:12px;padding:6px 4px}
button.link{border:none;background:none;color:var(--muted);padding:4px;text-decoration:underline}
.toast{position:fixed;right:22px;bottom:22px;background:#111827;color:#fff;padding:10px 14px;border-radius:9px;font-size:13px;opacity:0;transform:translateY(8px);transition:.2s;max-width:420px}
.banner{display:flex;align-items:center;gap:10px;background:#eef8f1;border:1px solid #bfe3cb;color:#11833c;border-radius:12px;padding:12px 16px;margin-bottom:14px;font-size:13px}
.banner.hidden{display:none}
.spinner{width:14px;height:14px;border:2px solid #bfe3cb;border-top-color:#16a34a;border-radius:50%;animation:spin .8s linear infinite;flex:0 0 auto}
@keyframes spin{to{transform:rotate(360deg)}}
.toast.show{opacity:1;transform:none}
@media(max-width:820px){.stats{grid-template-columns:repeat(2,1fr)}}
";

        public const string Js = @"var $=function(id){return document.getElementById(id)};
var state={accounts:[]};
function esc(v){return String(v==null?'':v).replace(/[&<>""']/g,function(c){return {'&':'&amp;','<':'&lt;','>':'&gt;','""':'&quot;',""'"":'&#39;'}[c]})}
function api(path,opts){return fetch(path,opts||{}).then(function(r){return r.text()}).then(function(t){try{return JSON.parse(t)}catch(e){return {error:t}}})}
var toastTimer=null;
function toast(msg){var t=$('toast');if(!t){t=document.createElement('div');t.id='toast';t.className='toast';document.body.appendChild(t)}t.textContent=msg;t.classList.add('show');clearTimeout(toastTimer);toastTimer=setTimeout(function(){t.classList.remove('show')},2600)}
function palette(id){var colors=['#16a34a','#0ea5e9','#8b5cf6','#f59e0b','#ef4444','#14b8a6','#6366f1'];var h=0;for(var i=0;i<id.length;i++){h=(h*31+id.charCodeAt(i))>>>0}return colors[h%colors.length]}
function badge(a){if(!a.enabled)return '<span class=""badge na"">—</span>';if(a.checkedIn)return '<span class=""badge done"">已签到</span>';return '<span class=""badge pending"">未签到</span>'}
function statusDot(a){var cls=a.statusText==='正常'?'ok':(a.statusText==='已停用'?'':'bad');return '<span class=""dot '+cls+'"">'+esc(a.statusText)+'</span>'}
function render(s){
  state=s;
  var st=s.stats||{};
  $('st-total').textContent=st.total||0;$('st-checked').textContent=st.checked||0;
  $('st-credits').textContent=Number(st.credits||0).toLocaleString(undefined,{maximumFractionDigits:2});$('st-enabled').textContent=st.enabled||0;
  var note=$('st-credits-note');
  if(note){note.textContent=(st.unknown&&st.unknown>0)?('还有 '+st.unknown+' 个账号未获取'):(st.total?('已汇总 '+st.total+' 个账号'):'')}
  $('count').textContent=(st.total||0)+' 个账号';
  var tbody=$('rows');tbody.innerHTML='';
  if(!s.accounts||s.accounts.length===0){tbody.innerHTML='<tr><td colspan=""6"" class=""empty"">还没有账号。请在 Trae CN 登录后点右上角“添加当前账号”。</td></tr>'}
  else{s.accounts.forEach(function(a){tbody.appendChild(row(a))})}
  if(s.schedule){$('auto').checked=!!s.schedule.enabled;if(s.schedule.time)$('time').value=s.schedule.time}
  if(s.logs&&s.logs.length){$('logs').textContent=s.logs.slice().reverse().join('\n')}else{$('logs').textContent='暂无日志'}
  if(s.version)$('ver').textContent=s.version;
  $('conn').textContent='运行中';$('conn').style.color='#11833c';
}
function row(a){
  var tr=document.createElement('tr');
  var initial=esc((a.label||'?').trim().charAt(0).toUpperCase());
  var color=palette(a.id||'');
  var exp=a.expText?(esc(a.expText)+(a.remainText?' · '+esc(a.remainText):'')):'JWT 有效期未知';
  var credits=(a.balance===null||a.balance===undefined)?'-':Number(a.balance).toLocaleString(undefined,{maximumFractionDigits:2});
  var checked=!!a.enabled;
  tr.innerHTML='<td><div class=""acct""><span class=""avatar"" style=""background:'+color+'"">'+initial+'</span><div><strong>'+esc(a.label)+'</strong><small>'+esc(a.shortId||a.id)+' · '+esc(a.region||'-')+'</small><small>'+exp+'</small></div></div></td>'+
    '<td>'+statusDot(a)+(a.error?'<small style=""color:#b91c1c;display:block;margin-top:4px"">'+esc(a.error)+'</small>':'')+'</td>'+
    '<td>'+badge(a)+'</td>'+
    '<td class=""num"">'+credits+'</td>'+
    '<td><label class=""switch""><input type=""checkbox"" data-act=""toggle"" data-id=""'+esc(a.id)+'"" '+(checked?'checked':'')+'><span></span></label></td>'+
    '<td class=""ops""><button data-act=""check"" data-id=""'+esc(a.id)+'"">签到</button><button class=""danger"" data-act=""del"" data-id=""'+esc(a.id)+'"">删除</button></td>';
  return tr;
}
function load(){api('/api/state').then(render).catch(function(){$('conn').textContent='连接失败';$('conn').style.color='#dc2626'})}
$('refresh').onclick=function(){
  var b=$('refresh');b.disabled=true;b.textContent='刷新中…';
  api('/api/refresh-points',{method:'POST'}).then(function(s){render(s);toast('积分已刷新')}).catch(function(e){toast('刷新失败：'+e)}).then(function(){b.disabled=false;b.textContent='刷新积分'});
};
$('sync').onclick=function(){
  var b=$('sync');b.disabled=true;b.textContent='同步中…';
  api('/api/capture',{method:'POST'}).then(function(r){toast(r.message||'完成');load()}).catch(function(e){toast('同步失败：'+e)}).then(function(){b.disabled=false;b.textContent='同步当前账号'});
};
var loginTimer=null;
function setBanner(show,msg){var b=$('login-banner');if(!b)return;b.classList.toggle('hidden',!show);if(msg)$('login-msg').textContent=msg}
function pollLogin(){
  if(loginTimer)clearInterval(loginTimer);
  loginTimer=setInterval(function(){
    api('/api/login/status').then(function(s){
      if(s&&s.active){setBanner(true,s.message||'正在等待 Trae 登录…');return}
      clearInterval(loginTimer);loginTimer=null;
      if(s&&s.status==='success'){setBanner(false);toast(s.message||'账号已添加');load()}
      else if(s&&s.status==='error'){setBanner(false);toast(s.message||'登录失败')}
      else{setBanner(false)}
    });
  },2000);
  api('/api/login/status').then(function(s){if(s&&s.active)setBanner(true,s.message||'正在等待 Trae 登录…')});
}
$('addlogin').onclick=function(){
  var b=$('addlogin');b.disabled=true;b.textContent='正在打开…';
  api('/api/login/start',{method:'POST'}).then(function(r){
    if(!r.ok){toast(r.message||'打开失败');return}
    toast(r.message||'已打开登录窗口');
    setBanner(true,'已打开 Trae 登录窗口，请完成登录，完成后会自动收录…');
    pollLogin();
  }).catch(function(e){toast('打开失败：'+e)}).then(function(){b.disabled=false;b.textContent='添加账户'});
};
$('login-cancel').onclick=function(){api('/api/login/cancel',{method:'POST'}).then(function(){setBanner(false);toast('已取消登录')})};
$('checkall').onclick=function(){
  var b=$('checkall');b.disabled=true;b.textContent='签到中…';
  api('/api/checkin-all',{method:'POST'}).then(function(r){var ok=0,fail=0;(r.results||[]).forEach(function(x){x.ok?ok++:fail++});toast('完成：成功 '+ok+'，失败 '+fail);load()}).catch(function(e){toast('请求失败：'+e)}).then(function(){b.disabled=false;b.textContent='全部签到'});
};
$('rows').addEventListener('click',function(ev){
  var el=ev.target;if(!el||!el.getAttribute)return;
  var act=el.getAttribute('data-act');var id=el.getAttribute('data-id');if(!act||!id)return;
  if(act==='check'){
    el.disabled=true;el.textContent='签到中';
    api('/api/accounts/'+encodeURIComponent(id)+'/checkin',{method:'POST'}).then(function(r){toast(r.message||'完成');load()}).catch(function(e){toast('失败：'+e)}).then(function(){el.disabled=false;el.textContent='签到'});
  }else if(act==='del'){
    if(!confirm('确定删除这个账号吗？'))return;
    api('/api/accounts/'+encodeURIComponent(id),{method:'DELETE'}).then(function(){toast('已删除');load()});
  }
});
$('rows').addEventListener('change',function(ev){
  var el=ev.target;if(!el||el.getAttribute('data-act')!=='toggle')return;
  var id=el.getAttribute('data-id');
  api('/api/accounts/'+encodeURIComponent(id)+'/toggle',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled:el.checked})}).then(function(r){toast(r.ok?('已'+(el.checked?'启用':'停用')):'操作失败');load()});
});
$('save').onclick=function(){
  var d={enabled:$('auto').checked,time:$('time').value};
  api('/api/schedule',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(d)}).then(function(r){toast(r.message||'已保存');load()});
};
$('quit').onclick=function(){api('/api/quit',{method:'POST'}).then(function(){document.body.innerHTML='<div style=""padding:80px;text-align:center;color:#6b7785"">后台已退出，可以关闭此页面。</div>'})};
api('/api/login/status').then(function(s){if(s&&s.active){setBanner(true,s.message||'正在等待 Trae 登录…');pollLogin()}});
load();setInterval(load,30000);
";
    }
}
