namespace DingDongLauncher;

internal static class Program
{
	[STAThread]
	private static int Main(string[] args)
	{
		if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
		{
			string targetDir = GetArg(args, "--target-dir")
				?? Path.Combine(Path.GetTempPath(), "DingDongLauncher-SelfTest-" + Guid.NewGuid().ToString("N")[..8]);
			string? explicitTml = GetArg(args, "--tml-dir");
			return SelfTestRunner.Run(targetDir, explicitTml);
		}

		// P0-5: Single-instance Mutex for GUI mode
		using var mutex = new Mutex(initiallyOwned: true, @"Local\DingDongLauncher_SingleInstance", out bool createdNew);
		string? screenshotPath = GetArg(args, "--screenshot");
		if (!createdNew && string.IsNullOrWhiteSpace(screenshotPath))
		{
			MessageBox.Show(
				"DingDong x10 Launcher is already open.",
				"DingDong ×10",
				MessageBoxButtons.OK,
				MessageBoxIcon.Information);
			return 0;
		}

		ApplicationConfiguration.Initialize();
		if (!string.IsNullOrWhiteSpace(screenshotPath))
		{
			using var form = new MainForm();
			form.Shown += (_, _) =>
			{
				form.Refresh();
				using var bmp = new Bitmap(form.Width, form.Height);
				form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
				string? dir = Path.GetDirectoryName(Path.GetFullPath(screenshotPath));
				if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
				bmp.Save(screenshotPath, System.Drawing.Imaging.ImageFormat.Png);
				form.Close();
			};
			Application.Run(form);
			return 0;
		}

		Application.Run(new MainForm());
		return 0;
	}

	private static string? GetArg(string[] args, string name)
	{
		int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
		return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
	}
}
