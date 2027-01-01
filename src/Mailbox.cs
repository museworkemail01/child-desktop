using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;

// 文件信箱（file-based command mailbox）
// 目录: <Worker.exe 所在目录>\mailbox\{inbox,outbox,done}
// 命令: inbox\<id>.json  {"id":"...","action":"screenshot|click|move|wheel|type|key|open_notepad|list_windows|ping","x":0,"y":0,"delta":0,"text":"...","key":"ENTER"}
// 完成标记: inbox\<id>.json.ready —— 写入方写完命令文件后最后创建 ready 标记
//   兼容旧写入方：没有 ready 时，要求文件长度与最后写入时间连续两轮不变才处理
// 结果: outbox\<id>.result.json ; 截图 outbox\<id>.jpg
// 幂等: processed.txt 记录已执行 id，重复命令不重跑（at-most-once）
// STOP: mailbox\STOP 或上级目录 STOP 存在即整体停止：拒收并消费全部命令，Worker 退出；
//   删除 STOP 不会自动恢复旧命令。
public static class Mailbox
{
    static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
    static readonly string Root = Path.Combine(BaseDir, "mailbox");
    static string Inbox { get { return Path.Combine(Root, "inbox"); } }
    static string Outbox { get { return Path.Combine(Root, "outbox"); } }
    static string Done { get { return Path.Combine(Root, "done"); } }
    static string ProcessedFile { get { return Path.Combine(Root, "processed.txt"); } }
    static string StopFile { get { return Path.Combine(Root, "STOP"); } }
    static string StopFileBase { get { return Path.Combine(BaseDir, "STOP"); } }

    static HashSet<string> processed = null;
    // 稳定检测缓存：文件路径 -> 上次观测的 (长度, 最后写入时间 UTC)
    static Dictionary<string, long> lastLen = new Dictionary<string, long>();
    static Dictionary<string, DateTime> lastTime = new Dictionary<string, DateTime>();

    public static bool IsStopped()
    {
        try { return File.Exists(StopFile) || File.Exists(StopFileBase); }
        catch { return false; }
    }

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(Inbox);
        Directory.CreateDirectory(Outbox);
        Directory.CreateDirectory(Done);
        processed = new HashSet<string>();
        if (File.Exists(ProcessedFile))
        {
            foreach (string line in File.ReadAllLines(ProcessedFile))
            {
                string t = line.Trim();
                if (t.Length > 0) processed.Add(t);
            }
        }
    }

    // 处理 inbox 里全部命令。STOP 时消费全部未处理命令并返回 -1（调用方应立即退出）。
    public static int Poll(Func<int> validate)
    {
        if (processed == null) EnsureDirs();
        string[] files;
        try { files = Directory.GetFiles(Inbox, "*.json"); }
        catch { return 0; }
        Array.Sort(files, CompareFileNames);

        if (IsStopped())
        {
            // STOP：拒收并消费全部命令（写 rejected 结果、移入 done），
            // 保证删除 STOP 后旧命令不会自动恢复执行
            foreach (string file in files)
            {
                try { RejectAndMove(file, "STOP file present"); } catch { }
            }
            return -1;
        }

        int n = 0;
        foreach (string file in files)
        {
            if (IsStopped()) break;
            ProcessOne(file, validate);
            n++;
        }
        return n;
    }

    static void RejectAndMove(string file, string reason)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        string json = "";
        try { json = File.ReadAllText(file, Encoding.UTF8); } catch { }
        string id = GetString(json, "id");
        if (string.IsNullOrEmpty(id) || !IsSafeId(id)) id = name;
        string action = GetString(json, "action");
        try
        {
            WriteResult(id, action, "rejected", reason, "");
            MoveToDone(file);
        }
        catch { }
    }

    static void ProcessOne(string file, Func<int> validate)
    {
        try
        {
            // 未写完检测：有 ready 标记立即处理；否则要求连续两轮稳定（防读到半截文件）
            if (!IsReadyOrStable(file)) return;

            string name = Path.GetFileNameWithoutExtension(file);
            string json = "";
            try { json = File.ReadAllText(file, Encoding.UTF8); }
            catch { return; } // 文件被占用，下轮再试

            string id = GetString(json, "id");
            if (string.IsNullOrEmpty(id)) id = name;
            string action = GetString(json, "action");

            // 防路径穿越：id 会拼进 outbox 结果/截图文件名
            if (!IsSafeId(id))
            {
                try
                {
                    WriteResult(name, "unknown", "rejected", "invalid id (path traversal)", "");
                    MoveToDone(file);
                }
                catch { }
                return;
            }

            string status = "ok";
            string detail = "";
            string screenshot = "";

            if (IsStopped())
            {
                status = "rejected"; detail = "STOP file present";
            }
            else if (processed.Contains(id))
            {
                status = "duplicate"; detail = "already processed, not re-executed";
            }
            else if (validate() != 0)
            {
                status = "rejected"; detail = "session validation failed";
            }
            else
            {
                try
                {
                    detail = Execute(id, action, json, out screenshot);
                }
                catch (Exception ex)
                {
                    // 执行中异常：可能已部分生效，按协议记 unknown，并记入已处理防止重跑
                    status = "unknown"; detail = ex.Message;
                }
                processed.Add(id);
                try { File.AppendAllText(ProcessedFile, id + "\r\n", Encoding.UTF8); } catch { }
            }

            try
            {
                WriteResult(id, action, status, detail, screenshot);
                MoveToDone(file);
            }
            catch (Exception ex)
            {
                // 结果发布失败：命令留在 inbox；id 已入 processed，
                // 下轮按 duplicate 重发结果，不会重复执行
                try
                {
                    File.AppendAllText(Path.Combine(Root, "mailbox-error.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " +
                        file + " -> " + ex.Message + Environment.NewLine);
                }
                catch { }
            }
        }
        catch
        {
            // 单条命令处理绝不拖垮 Worker 主循环
        }
    }

    // 有 ready 标记 → 立即处理；无标记 → 长度与 mtime 连续两轮不变才处理
    static bool IsReadyOrStable(string file)
    {
        try
        {
            if (File.Exists(file + ".ready")) return true;
            FileInfo fi = new FileInfo(file);
            if (!fi.Exists) return false;
            long len = fi.Length;
            DateTime t = fi.LastWriteTimeUtc;
            long prevLen;
            DateTime prevTime;
            bool hadLen = lastLen.TryGetValue(file, out prevLen);
            bool hadTime = lastTime.TryGetValue(file, out prevTime);
            lastLen[file] = len;
            lastTime[file] = t;
            return hadLen && hadTime && prevLen == len && prevTime == t;
        }
        catch
        {
            return false;
        }
    }

    static void MoveToDone(string file)
    {
        try
        {
            string dest = Path.Combine(Done, Path.GetFileName(file));
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(file, dest);
        }
        catch { }
        try { if (File.Exists(file + ".ready")) File.Delete(file + ".ready"); } catch { }
        lastLen.Remove(file);
        lastTime.Remove(file);
    }

    // id 只允许安全字符，防路径穿越与非法文件名
    static bool IsSafeId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        foreach (char c in id)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
            if (!ok) return false;
        }
        return true;
    }

    // 按数字 id 排序（2 < 10），解析失败回退字典序
    static int CompareFileNames(string a, string b)
    {
        int ia, ib;
        string na = Path.GetFileNameWithoutExtension(a);
        string nb = Path.GetFileNameWithoutExtension(b);
        bool pa = int.TryParse(na, NumberStyles.Integer, CultureInfo.InvariantCulture, out ia);
        bool pb = int.TryParse(nb, NumberStyles.Integer, CultureInfo.InvariantCulture, out ib);
        if (pa && pb) return ia.CompareTo(ib);
        return string.CompareOrdinal(na, nb);
    }

    static string Execute(string id, string action, string json, out string screenshot)
    {
        screenshot = "";
        switch (action)
        {
            case "ping":
                return "pong";
            case "screenshot":
                screenshot = id + ".jpg";
                Worker.SaveScreenshot(Path.Combine(Outbox, screenshot), ImageFormat.Jpeg, 80L);
                return "saved";
            case "click":
                Worker.MouseClickLeft(GetInt(json, "x"), GetInt(json, "y"));
                return "clicked";
            case "move":
                Worker.MouseMoveAbsolute(GetInt(json, "x"), GetInt(json, "y"));
                return "moved";
            case "wheel":
                Worker.MouseWheel(GetInt(json, "delta"));
                return "scrolled";
            case "type":
                Worker.TypeText(GetString(json, "text") ?? "");
                return "typed";
            case "key":
                Worker.SendKeyPress(KeyCode(GetString(json, "key")));
                return "key sent";
            case "open_notepad":
                Worker.OpenNotepadAndFocus();
                return "notepad opened";
            case "list_windows":
                return string.Join(" | ", Worker.ListVisibleWindows().ToArray());
            default:
                throw new Exception("action not in allowlist: " + action);
        }
    }

    static ushort KeyCode(string key)
    {
        if (key == null) throw new Exception("missing key");
        switch (key.ToUpperInvariant())
        {
            case "ENTER": return 0x0D;
            case "ESC": return 0x1B;
            case "TAB": return 0x09;
            case "SPACE": return 0x20;
            case "BACKSPACE": return 0x08;
            case "DELETE": return 0x2E;
            case "UP": return 0x26;
            case "DOWN": return 0x28;
            case "LEFT": return 0x25;
            case "RIGHT": return 0x27;
            case "HOME": return 0x24;
            case "END": return 0x23;
            default:
                if (key.Length == 1)
                {
                    char c = char.ToUpperInvariant(key[0]);
                    // 仅允许字母/数字：其字符码恰好等于对应 VK 码（VK_A..VK_Z / VK_0..VK_9）。
                    // 其他可打印字符的字符码与 VK 码不一致，会打出错误按键，故禁止。
                    if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                        return (ushort)c;
                }
                throw new Exception("key not in allowlist: " + key);
        }
    }

    static void WriteResult(string id, string action, string status, string detail, string screenshot)
    {
        // 防御：id 直接拼进结果/截图文件名，超过 64 字符会逼近 Windows 文件名上限
        // 导致结果永远写不出来（命令滞留 inbox）。协议本就限定 id ≤ 64，这里兜底截断。
        if (id.Length > 64) id = id.Substring(0, 64);
        string body = "{\"id\":\"" + Esc(id) + "\",\"action\":\"" + Esc(action ?? "") +
            "\",\"status\":\"" + status + "\",\"detail\":\"" + Esc(detail ?? "") +
            "\",\"screenshot\":\"" + Esc(screenshot ?? "") +
            "\",\"time\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\"}";
        string tmp = Path.Combine(Outbox, id + ".result.tmp");
        string dest = Path.Combine(Outbox, id + ".result.json");
        File.WriteAllText(tmp, body, new UTF8Encoding(false));
        if (File.Exists(dest)) File.Delete(dest);
        File.Move(tmp, dest);
    }

    static string Esc(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }

    static string GetString(string json, string field)
    {
        Match m = Regex.Match(json, "\"" + field + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        if (!m.Success) return null;
        return Unescape(m.Groups[1].Value);
    }

    static int GetInt(string json, string field)
    {
        Match m = Regex.Match(json, "\"" + field + "\"\\s*:\\s*(-?\\d+)");
        if (!m.Success) return 0;
        int v; int.TryParse(m.Groups[1].Value, out v); return v;
    }

    static string Unescape(string s)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char c = s[++i];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'u':
                        if (i + 4 < s.Length)
                        {
                            int code;
                            if (int.TryParse(s.Substring(i + 1, 4),
                                System.Globalization.NumberStyles.HexNumber, null, out code))
                            {
                                sb.Append((char)code); i += 4;
                            }
                        }
                        break;
                    default: sb.Append(c); break;
                }
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
