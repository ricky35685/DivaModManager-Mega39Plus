using Microsoft.Win32;
using System;
using System.IO;

namespace DivaModManager
{
    public static class RegistryConfig
    {
        private const string ProtocolKey = @"Software\Classes\DivaModManager";
        private const string CommandKey = @"shell\open\command";

        internal static string LastError { get; private set; }

        internal static string DownloadCommand(string directory) =>
            $"\"{Path.Combine(directory, "DivaModManager.exe")}\" -download \"%1\"";

        internal static bool CanRegister(string directory, string processPath) =>
            String.Equals(Path.Combine(directory, "DivaModManager.exe"), processPath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(processPath);

        public static bool InstallGBHandler()
        {
            LastError = null;
            try
            {
                // Only the running manager can take ownership of the protocol.
                // A resource host or a temporary profile must never redirect it.
                var directory = AppContext.BaseDirectory;
                if (!CanRegister(directory, Environment.ProcessPath))
                {
                    LastError = "未找到正在运行的 DivaModManager.exe，已保留原有的一键安装关联。";
                    return false;
                }
                var command = DownloadCommand(directory);
                using var protocol = Registry.CurrentUser.CreateSubKey(ProtocolKey)
                    ?? throw new IOException("不能写入当前用户的下载协议。");
                using var open = protocol.CreateSubKey(CommandKey)
                    ?? throw new IOException("不能写入一键安装的启动命令。");

                // Avoid rewriting an unchanged protocol on every launch.
                if (protocol.GetValue("") as string != "URL:divamodmanager")
                    protocol.SetValue("", "URL:divamodmanager");
                if (protocol.GetValue("URL Protocol") as string != "")
                    protocol.SetValue("URL Protocol", "");
                if (open.GetValue("") as string != command)
                    open.SetValue("", command);
                return true;
            }
            catch (Exception error) when (ModLoader.IsConfigError(error))
            {
                LastError = $"无法注册一键安装链接，仍可在管理器内下载模组。{UserErrorMessage.From(error)}";
                return false;
            }
        }
    }
}
