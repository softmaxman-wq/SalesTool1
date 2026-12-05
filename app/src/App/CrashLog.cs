using System;
using System.IO;

namespace SalesTool
{
    // 꺼짐 기록 (v2.2.7): 판매도구가 갑자기 꺼졌을 때 원인을 찾으려고 crash.log 에 남김
    //  - 켜져 있는 동안 running.flag 에 "마지막으로 하던 일"을 계속 적어 둠
    //  - 정상으로 끄면(창 닫기·업데이트) running.flag 를 지움
    //  - 다음에 켰을 때 running.flag 가 남아 있으면 = 지난번에 갑자기 꺼진 것 → 마지막으로 하던 일을 crash.log 에 적음
    //  - 처리 못 한 오류, 창이 닫힌 이유(사용자·윈도우 종료·작업 관리자), 브라우저(WebView2) 프로세스가 죽은 것도 적음
    public static class CrashLog
    {
        static readonly object gate = new object();
        static string Dir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        static string LogPath { get { return Path.Combine(Dir, "crash.log"); } }
        static string FlagPath { get { return Path.Combine(Dir, "running.flag"); } }
        static string lastBeat = "";
        static DateTime lastWrite = DateTime.MinValue;

        public static void Log(string msg)
        {
            try
            {
                lock (gate)
                {
                    // 너무 커지지 않게 (1MB 넘으면 뒤쪽 절반만 남김)
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 1024 * 1024) { string t = File.ReadAllText(LogPath); File.WriteAllText(LogPath, t.Substring(t.Length / 2)); }
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine);
                }
            }
            catch { }
        }

        public static void Start(string version)
        {
            try
            {
                if (File.Exists(FlagPath))
                {
                    string last = File.ReadAllText(FlagPath).Trim();
                    Log("지난번에 갑자기 꺼짐 (정상 종료 기록 없음). 마지막 기록: " + last);
                }
                Log("켜짐 v" + version);
                lastBeat = "켜짐";
                File.WriteAllText(FlagPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | 켜짐 v" + version);
            }
            catch { }
        }

        // 지금 하는 일 (같은 말이면 30초에 한 번만 다시 적음)
        public static void Beat(string what)
        {
            try
            {
                if (what == lastBeat && (DateTime.Now - lastWrite).TotalSeconds < 30) return;
                lastBeat = what; lastWrite = DateTime.Now;
                lock (gate) File.WriteAllText(FlagPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + what);
            }
            catch { }
        }

        public static void CleanExit(string why)
        {
            try { Log("정상 종료: " + why); lock (gate) { if (File.Exists(FlagPath)) File.Delete(FlagPath); } } catch { }
        }
    }
}
