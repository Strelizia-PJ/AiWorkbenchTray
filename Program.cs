namespace AiWorkbenchTray;

internal static class Program
{
    // 单实例互斥锁，防止用户重复启动多个右下角托盘图标
    private const string SingleInstanceMutexName = "Global\\AiWorkbenchTray_SingleInstance_Mutex";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "AI 工作台已在电脑右下角托盘运行中，请直接点击右下角托盘图标。",
                "AI 工作台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
            );
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext());
    }
}
