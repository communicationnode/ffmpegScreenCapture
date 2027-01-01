using System;
using System.IO;

namespace ComChat.Services {

    /// <summary>
    /// Лог необработанных/фатальных исключений (crashlog.txt) для отладки
    /// падений видеопайплайна. Писатель защищён: сбой лога не роняет приложение.
    /// </summary>
    internal static class CrashLog {

        public static void Write(string text) {
            try {
                File.AppendAllText(
                    Path.Combine(AppContext.BaseDirectory, "crashlog.txt"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + "\n");
            }
            catch { }
        }
    }
}