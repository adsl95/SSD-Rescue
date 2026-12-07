namespace SSDRescue;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "Local\\SSDRescueV3_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("SSD-Rescue V3 已经在运行。为避免同一任务被两个进程同时写入，请使用现有窗口。",
                "SSD-Rescue V3", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
