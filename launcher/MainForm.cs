using System.Diagnostics;
using System.Globalization;

namespace DingDongLauncher;

internal sealed class DarkProgressBar : Control
{
	private int _value;
	private int _maximum = 72;
	private Color _fillColor = Color.FromArgb(46, 160, 67);

	public DarkProgressBar()
	{
		DoubleBuffered = true;
		SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
		BackColor = Color.FromArgb(13, 17, 23);
	}

	public int Maximum
	{
		get => _maximum;
		set { _maximum = Math.Max(1, value); Invalidate(); }
	}

	public int Value
	{
		get => _value;
		set { _value = Math.Clamp(value, 0, _maximum); Invalidate(); }
	}

	public Color FillColor
	{
		get => _fillColor;
		set { _fillColor = value; Invalidate(); }
	}

	protected override void OnPaint(PaintEventArgs e)
	{
		base.OnPaint(e);
		var g = e.Graphics;
		using var bg = new SolidBrush(Color.FromArgb(13, 17, 23));
		using var border = new Pen(Color.FromArgb(48, 56, 72));
		g.FillRectangle(bg, 0, 0, Width, Height);

		int fillW = (int)Math.Round((Width - 2) * (_value / (double)_maximum));
		if (fillW > 0)
		{
			using var fill = new SolidBrush(_fillColor);
			g.FillRectangle(fill, 1, 1, fillW, Height - 2);
		}
		g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
	}
}

public sealed class MainForm : Form
{
	private static readonly Color BgMain = Color.FromArgb(18, 21, 28);
	private static readonly Color BgCard = Color.FromArgb(27, 32, 43);
	private static readonly Color BorderSubtle = Color.FromArgb(48, 56, 72);
	private static readonly Color TextPrimary = Color.FromArgb(230, 237, 243);
	private static readonly Color TextMuted = Color.FromArgb(139, 148, 158);
	private static readonly Color AccentSteam = Color.FromArgb(45, 91, 255);
	private static readonly Color AccentSteamHover = Color.FromArgb(65, 110, 255);
	private static readonly Color AccentPlay = Color.FromArgb(35, 134, 54);
	private static readonly Color AccentPlayHover = Color.FromArgb(46, 160, 67);
	private static readonly Color AccentPlayMuted = Color.FromArgb(30, 77, 43);
	private static readonly Color AccentGreen = Color.FromArgb(63, 185, 80);
	private static readonly Color AccentWarn = Color.FromArgb(210, 153, 34);
	private static readonly Color AccentErr = Color.FromArgb(248, 81, 73);

	private bool _ru;
	private bool _busy;
	private string? _explicitTmlDir;
	private SteamLocation? _steam;
	private KitInfo? _kit;
	private ModScanResult? _scan;

	private readonly Label _lblTitle = new();
	private readonly Label _lblSubtitle = new();
	private readonly Button _btnLang = new();
	private readonly Panel _cardStatus = new();
	private readonly Label _lblSteam = new();
	private readonly Button _btnBrowse = new();
	private readonly Label _lblEngine = new();
	private readonly Label _lblMods = new();
	private readonly DarkProgressBar _pbMods = new();
	private readonly Label _lblMode = new();
	private readonly RadioButton _rbFull = new();
	private readonly RadioButton _rbSolo = new();
	private readonly Button _btnSubscribe = new();
	private readonly Button _btnPlay = new();
	private readonly CheckBox _chkShortcut = new();
	private readonly LinkLabel _lnkOpenDir = new();
	private readonly LinkLabel _lnkCollection = new();
	private readonly Label _lblFooter = new();
	private readonly System.Windows.Forms.Timer _pollTimer = new();

	public MainForm()
	{
		_ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase) ||
		      CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("uk", StringComparison.OrdinalIgnoreCase);

		Text = "DingDong x10 — Continental Overhaul";
		ClientSize = new Size(580, 472);
		FormBorderStyle = FormBorderStyle.FixedSingle;
		MaximizeBox = false;
		StartPosition = FormStartPosition.CenterScreen;
		BackColor = BgMain;
		ForeColor = TextPrimary;
		AutoScaleMode = AutoScaleMode.Dpi;
		Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

		BuildLayout();
		ApplyLanguage();

		try
		{
			_kit = LauncherEngine.ExtractEmbeddedKit(LauncherEngine.GetDefaultEngineRoot());
		}
		catch (Exception ex)
		{
			_lblFooter.Text = "Kit error: " + ex.Message;
			_lblFooter.ForeColor = AccentErr;
		}

		RefreshState();

		_pollTimer.Interval = 2000;
		_pollTimer.Tick += (_, _) => { if (!_busy) RefreshState(); };
		_pollTimer.Start();
	}

	private void BuildLayout()
	{
		// Header (sized for 100-150% DPI without clipping)
		_lblTitle.Location = new Point(22, 16);
		_lblTitle.Size = new Size(468, 28);
		_lblTitle.Font = new Font("Segoe UI", 12.5f, FontStyle.Bold);
		_lblTitle.ForeColor = TextPrimary;
		_lblTitle.AutoEllipsis = true;
		Controls.Add(_lblTitle);

		_lblSubtitle.Location = new Point(24, 45);
		_lblSubtitle.Size = new Size(470, 20);
		_lblSubtitle.Font = new Font("Segoe UI", 8.5f);
		_lblSubtitle.ForeColor = TextMuted;
		_lblSubtitle.AutoEllipsis = true;
		Controls.Add(_lblSubtitle);

		_btnLang.Location = new Point(496, 18);
		_btnLang.Size = new Size(62, 28);
		_btnLang.FlatStyle = FlatStyle.Flat;
		_btnLang.FlatAppearance.BorderColor = BorderSubtle;
		_btnLang.BackColor = BgCard;
		_btnLang.ForeColor = TextPrimary;
		_btnLang.Cursor = Cursors.Hand;
		_btnLang.Click += (_, _) => { _ru = !_ru; ApplyLanguage(); RefreshState(); };
		Controls.Add(_btnLang);

		// Status card
		_cardStatus.Location = new Point(22, 76);
		_cardStatus.Size = new Size(536, 128);
		_cardStatus.BackColor = BgCard;
		_cardStatus.Paint += (_, e) =>
		{
			using var pen = new Pen(BorderSubtle);
			e.Graphics.DrawRectangle(pen, 0, 0, _cardStatus.Width - 1, _cardStatus.Height - 1);
		};
		Controls.Add(_cardStatus);

		_lblSteam.Location = new Point(14, 12);
		_lblSteam.Size = new Size(422, 22);
		_lblSteam.AutoEllipsis = true;
		_cardStatus.Controls.Add(_lblSteam);

		_btnBrowse.Location = new Point(440, 9);
		_btnBrowse.Size = new Size(84, 26);
		_btnBrowse.FlatStyle = FlatStyle.Flat;
		_btnBrowse.FlatAppearance.BorderColor = BorderSubtle;
		_btnBrowse.BackColor = BgMain;
		_btnBrowse.ForeColor = TextPrimary;
		_btnBrowse.Font = new Font("Segoe UI", 8.5f);
		_btnBrowse.Cursor = Cursors.Hand;
		_btnBrowse.Click += (_, _) => BrowseForTml();
		_cardStatus.Controls.Add(_btnBrowse);

		_lblEngine.Location = new Point(14, 42);
		_lblEngine.Size = new Size(508, 22);
		_lblEngine.AutoEllipsis = true;
		_cardStatus.Controls.Add(_lblEngine);

		_lblMods.Location = new Point(14, 72);
		_lblMods.Size = new Size(508, 22);
		_lblMods.AutoEllipsis = true;
		_cardStatus.Controls.Add(_lblMods);

		_pbMods.Location = new Point(14, 98);
		_pbMods.Size = new Size(508, 16);
		_pbMods.Maximum = 72;
		_cardStatus.Controls.Add(_pbMods);

		// Mode selector
		_lblMode.Location = new Point(24, 216);
		_lblMode.Size = new Size(76, 22);
		_lblMode.ForeColor = TextMuted;
		Controls.Add(_lblMode);

		_rbFull.Location = new Point(104, 214);
		_rbFull.Size = new Size(265, 24);
		_rbFull.Checked = true;
		_rbFull.ForeColor = TextPrimary;
		_rbFull.CheckedChanged += (_, _) => UpdateButtons();
		Controls.Add(_rbFull);

		_rbSolo.Location = new Point(376, 214);
		_rbSolo.Size = new Size(182, 24);
		_rbSolo.ForeColor = TextPrimary;
		_rbSolo.CheckedChanged += (_, _) => UpdateButtons();
		Controls.Add(_rbSolo);

		// Button 1: Subscribe
		_btnSubscribe.Location = new Point(22, 250);
		_btnSubscribe.Size = new Size(536, 48);
		_btnSubscribe.FlatStyle = FlatStyle.Flat;
		_btnSubscribe.FlatAppearance.BorderSize = 0;
		_btnSubscribe.BackColor = AccentSteam;
		_btnSubscribe.FlatAppearance.MouseOverBackColor = AccentSteamHover;
		_btnSubscribe.ForeColor = Color.White;
		_btnSubscribe.Font = new Font("Segoe UI", 10.8f, FontStyle.Bold);
		_btnSubscribe.Cursor = Cursors.Hand;
		_btnSubscribe.Click += (_, _) => OpenCollection();
		Controls.Add(_btnSubscribe);

		// Button 2: Play x10
		_btnPlay.Location = new Point(22, 310);
		_btnPlay.Size = new Size(536, 56);
		_btnPlay.FlatStyle = FlatStyle.Flat;
		_btnPlay.FlatAppearance.BorderSize = 0;
		_btnPlay.BackColor = AccentPlay;
		_btnPlay.FlatAppearance.MouseOverBackColor = AccentPlayHover;
		_btnPlay.ForeColor = Color.White;
		_btnPlay.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
		_btnPlay.Cursor = Cursors.Hand;
		_btnPlay.Click += async (_, _) => await LaunchAsync();
		Controls.Add(_btnPlay);

		// Bottom row
		_chkShortcut.Location = new Point(24, 380);
		_chkShortcut.Size = new Size(275, 24);
		_chkShortcut.Checked = !File.Exists(DesktopShortcut.GetDefaultDesktopLinkPath());
		_chkShortcut.ForeColor = TextMuted;
		Controls.Add(_chkShortcut);

		_lnkCollection.Location = new Point(308, 382);
		_lnkCollection.Size = new Size(130, 22);
		_lnkCollection.LinkColor = Color.FromArgb(100, 155, 255);
		_lnkCollection.TextAlign = ContentAlignment.MiddleRight;
		_lnkCollection.Click += (_, _) => OpenCollection();
		Controls.Add(_lnkCollection);

		_lnkOpenDir.Location = new Point(444, 382);
		_lnkOpenDir.Size = new Size(114, 22);
		_lnkOpenDir.LinkColor = TextMuted;
		_lnkOpenDir.TextAlign = ContentAlignment.MiddleRight;
		_lnkOpenDir.Click += (_, _) => OpenEngineFolder();
		Controls.Add(_lnkOpenDir);

		_lblFooter.Location = new Point(24, 416);
		_lblFooter.Size = new Size(534, 44);
		_lblFooter.Font = new Font("Segoe UI", 8.5f);
		_lblFooter.ForeColor = TextMuted;
		Controls.Add(_lblFooter);
	}

	private void ApplyLanguage()
	{
		_lblTitle.Text = "DINGDONG ×10 — Continental Overhaul";
		_lblSubtitle.Text = _ru
			? "Официальный лаунчер без консоли • Ваша папка Steam не меняется"
			: "Zero-CLI Official Launcher • Never modifies your Steam tModLoader";
		_btnLang.Text = _ru ? "EN" : "RU";
		_btnBrowse.Text = _ru ? "Выбрать..." : "Browse...";
		_lblMode.Text = _ru ? "Режим:" : "Mode:";
		_rbFull.Text = _ru ? "Полная сборка 72 мода ×10" : "Full 72-Mod Pack ×10";
		_rbSolo.Text = _ru ? "Только Solo ×10" : "Solo ×10 Only";
		_btnSubscribe.Text = _ru ? "1. ПОДПИСАТЬСЯ НА 72 МОДА В STEAM" : "1. SUBSCRIBE TO 72 MODS IN STEAM";
		_btnPlay.Text = _ru ? "▶  2. ИГРАТЬ В DINGDONG ×10" : "▶  2. PLAY DINGDONG ×10";
		_chkShortcut.Text = _ru ? "Создать ярлык на Рабочем столе" : "Create Desktop shortcut";
		_lnkCollection.Text = _ru ? "Коллекция Steam" : "Steam Collection";
		_lnkOpenDir.Text = _ru ? "Папка движка" : "Engine Folder";
	}

	public void RefreshState()
	{
		_steam = SteamLocator.Discover(_explicitTmlDir);
		if (_steam == null)
		{
			_lblSteam.Text = _ru
				? "● Steam / tModLoader: не найден — укажите папку вручную"
				: "● Steam / tModLoader: not found — please browse folder";
			_lblSteam.ForeColor = AccentErr;
			_lblEngine.Text = _ru ? "● Движок: ожидает папку tModLoader" : "● Engine: waiting for tModLoader folder";
			_lblEngine.ForeColor = TextMuted;
			_btnBrowse.Visible = true;
		}
		else
		{
			_lblSteam.Text = $"● Steam tML: {_steam.TmlDir}";
			_lblSteam.ForeColor = AccentGreen;
			_btnBrowse.Visible = false;

			if (_kit != null)
			{
				bool exactPin = LauncherEngine.MatchesPinnedTml(_steam.TmlDir, _kit, out _, out _);
				if (exactPin)
				{
					_lblEngine.Text = _ru
						? $"● Движок: Core Engine v{_kit.PinnedVersion} (SparseMap + RAM-патч готов)"
						: $"● Engine: Core Engine v{_kit.PinnedVersion} (SparseMap + RAM Patch ready)";
					_lblEngine.ForeColor = AccentGreen;
				}
				else
				{
					_lblEngine.Text = _ru
						? "● Движок: Safe Fallback (tML обновлён в Steam — RAM-профиль активен)"
						: "● Engine: Safe Fallback (Steam updated tML — RAM profile active)";
					_lblEngine.ForeColor = AccentWarn;
				}
			}
		}

		if (_kit != null)
		{
			_scan = SteamLocator.ScanInstalledMods(
				_steam?.WorkshopDir,
				SteamLocator.GetTmlDocumentsDir(),
				_kit.RequiredWorkshopIds,
				_kit.EnabledModNames);
			_pbMods.Maximum = Math.Max(1, _scan.TotalRequired);
			_pbMods.Value = Math.Min(_pbMods.Maximum, _scan.InstalledCount);

			if (_scan.InstalledCount >= _scan.TotalRequired)
			{
				_pbMods.FillColor = AccentPlayHover;
				_lblMods.Text = _ru
					? $"● Моды коллекции: {_scan.InstalledCount} / {_scan.TotalRequired} — всё готово к запуску!"
					: $"● Collection mods: {_scan.InstalledCount} / {_scan.TotalRequired} — ready to play!";
				_lblMods.ForeColor = AccentGreen;
			}
			else
			{
				_pbMods.FillColor = AccentWarn;
				_lblMods.Text = _ru
					? $"● Моды коллекции: {_scan.InstalledCount} / {_scan.TotalRequired} (нажмите шаг 1 → «Подписаться на всё»)"
					: $"● Collection mods: {_scan.InstalledCount} / {_scan.TotalRequired} (click Step 1 → 'Subscribe to all')";
				_lblMods.ForeColor = AccentWarn;
			}
		}

		UpdateButtons();
	}

	private void UpdateButtons()
	{
		bool solo = _rbSolo.Checked;
		bool all72 = _scan != null && _scan.InstalledCount >= _scan.TotalRequired;
		bool hasDingDong = _scan != null && _scan.DingDongInstalled;

		bool needSubscribe = solo ? !hasDingDong : !all72;
		_btnSubscribe.Visible = needSubscribe;
		_lnkCollection.Visible = !needSubscribe;

		if (needSubscribe)
		{
			_btnPlay.Location = new Point(22, 310);
			_btnPlay.Size = new Size(536, 56);
			_btnPlay.BackColor = AccentPlayMuted;
			_btnPlay.FlatAppearance.MouseOverBackColor = AccentPlay;
			_btnPlay.Text = _ru ? "▶  2. ИГРАТЬ В DINGDONG ×10" : "▶  2. PLAY DINGDONG ×10";
		}
		else
		{
			_btnPlay.Location = new Point(22, 256);
			_btnPlay.Size = new Size(536, 104);
			_btnPlay.BackColor = AccentPlay;
			_btnPlay.FlatAppearance.MouseOverBackColor = AccentPlayHover;
			_btnPlay.Text = _ru ? "▶  ИГРАТЬ В DINGDONG ×10" : "▶  PLAY DINGDONG ×10";
		}

		_btnPlay.Enabled = !_busy && _steam != null && _kit != null;
		if (!_busy)
		{
			_lblFooter.ForeColor = TextMuted;
			_lblFooter.Text = _ru
				? "Все настройки памяти (DOTNET GC), конфиги 72 модов и изолированное ядро применяются автоматически."
				: "All memory settings (DOTNET GC), 72-mod configs, and isolated ×10 engine are applied automatically.";
		}
	}

	private void BrowseForTml()
	{
		using var dlg = new FolderBrowserDialog
		{
			Description = _ru ? "Выберите папку tModLoader (где лежит tModLoader.dll)" : "Select tModLoader folder (containing tModLoader.dll)"
		};
		if (dlg.ShowDialog(this) == DialogResult.OK)
		{
			if (SteamLocator.IsValidTmlDir(dlg.SelectedPath))
			{
				_explicitTmlDir = dlg.SelectedPath;
				RefreshState();
			}
			else
			{
				MessageBox.Show(this,
					_ru ? "В выбранной папке не найден tModLoader.dll." : "tModLoader.dll was not found in that folder.",
					"DingDong ×10", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
		}
	}

	private void OpenCollection()
	{
		try
		{
			LauncherEngine.OpenUrl(LauncherEngine.IsSteamRunning()
				? LauncherEngine.CollectionSteamUrl
				: LauncherEngine.CollectionWebUrl);
		}
		catch
		{
			LauncherEngine.OpenUrl(LauncherEngine.CollectionWebUrl);
		}
	}

	private void OpenEngineFolder()
	{
		string root = LauncherEngine.GetDefaultEngineRoot();
		Directory.CreateDirectory(root);
		Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true });
	}

	private async Task LaunchAsync()
	{
		if (_steam == null || _kit == null || _busy) return;

		bool solo = _rbSolo.Checked;

		// P0-2: Smart mod completeness gate before launching
		if (_scan != null && !_scan.DingDongInstalled)
		{
			var r = MessageBox.Show(this,
				_ru
					? "Главный мод DingDong: Continental Overhaul ещё не скачан в Steam.\n\nОткрыть коллекцию в Steam прямо сейчас?"
					: "The main DingDong: Continental Overhaul mod is not downloaded in Steam yet.\n\nOpen the Steam Collection now?",
				"DingDong ×10",
				MessageBoxButtons.YesNo,
				MessageBoxIcon.Warning);
			if (r == DialogResult.Yes) OpenCollection();
			return;
		}

		if (!solo && _scan != null && _scan.InstalledCount < _scan.TotalRequired)
		{
			var r = MessageBox.Show(this,
				_ru
					? $"Скачано {_scan.InstalledCount} из {_scan.TotalRequired} модов коллекции.\n\nДа — открыть коллекцию в Steam (рекомендуется)\nНет — всё равно запустить игру"
					: $"Downloaded {_scan.InstalledCount} of {_scan.TotalRequired} collection mods.\n\nYes — open Steam Collection (recommended)\nNo — launch anyway",
				"DingDong ×10",
				MessageBoxButtons.YesNoCancel,
				MessageBoxIcon.Question);
			if (r == DialogResult.Yes) { OpenCollection(); return; }
			if (r == DialogResult.Cancel) return;
		}

		_busy = true;
		_btnPlay.Enabled = false;
		_btnSubscribe.Enabled = false;

		bool makeShortcut = _chkShortcut.Checked;
		string engineRoot = LauncherEngine.GetDefaultEngineRoot();

		try
		{
			if (!LauncherEngine.IsSteamRunning())
			{
				SetStatus(_ru ? "Запускаем Steam для подгрузки Workshop..." : "Starting Steam for Workshop mods...", AccentWarn);
				try { LauncherEngine.OpenUrl("steam://open/main"); } catch { }
				await Task.Delay(2500);
			}

			SetStatus(_ru ? "Подготовка изолированного движка ×10..." : "Preparing isolated ×10 engine...", AccentWarn);

			var engine = await Task.Run(() =>
				LauncherEngine.PrepareEngine(_steam.TmlDir, engineRoot, _kit, forceFallbackForTest: false,
					msg => BeginInvoke(() => SetStatus(msg, AccentWarn))));

			SetStatus(_ru ? "Применение конфигов ModPack (бэкап сохранён)..." : "Applying ModPack configs (backup saved)...", AccentWarn);
			try
			{
				await Task.Run(() => LauncherEngine.StageModPack(SteamLocator.GetTmlDocumentsDir(), _kit, solo));
			}
			catch (UnauthorizedAccessException)
			{
				// P1-6: Friendly Windows Defender Controlled Folder Access / OneDrive warning
				var cont = MessageBox.Show(this,
					_ru
						? "Windows (Defender / OneDrive) заблокировал запись конфигов в папку Документы\\My Games\\Terraria\\tModLoader.\n\nЗапустить игру без автоматической записи конфигов?"
						: "Windows (Defender / OneDrive) blocked writing configs to Documents\\My Games\\Terraria\\tModLoader.\n\nLaunch the game without auto-applying configs?",
					"DingDong ×10",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Warning);
				if (cont != DialogResult.Yes) return;
			}

			if (makeShortcut)
			{
				string? selfExe = Environment.ProcessPath;
				if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe))
				{
					DesktopShortcut.Create(
						DesktopShortcut.GetDefaultDesktopLinkPath(),
						selfExe,
						Path.GetDirectoryName(selfExe) ?? engineRoot,
						"DingDong x10 — Continental Overhaul");
				}
			}

			SetStatus(_ru
				? $"Запуск DingDong ×10 ({(engine.ReusedCache ? "кэш" : $"{engine.BuildSeconds}с")})..."
				: $"Launching DingDong ×10 ({(engine.ReusedCache ? "cached" : $"{engine.BuildSeconds}s")})...",
				AccentGreen);

			var psi = LauncherEngine.BuildLaunchProcessInfo(engine);
			Process.Start(psi);

			await Task.Delay(1500);
			SetStatus(_ru
				? "Игра запущена! Окно лаунчера можно закрыть."
				: "Game launched! You can close this launcher window.",
				AccentGreen);
		}
		catch (IOException)
		{
			string msg = _ru
				? "Игра уже запущена (файл tModLoader.dll занят). Закройте tModLoader и попробуйте снова."
				: "The game is already running (tModLoader.dll is locked). Close tModLoader and try again.";
			SetStatus(msg, AccentErr);
			MessageBox.Show(this, msg, "DingDong ×10", MessageBoxButtons.OK, MessageBoxIcon.Warning);
		}
		catch (Exception ex)
		{
			SetStatus((_ru ? "Ошибка запуска: " : "Launch error: ") + ex.Message, AccentErr);
			MessageBox.Show(this, ex.Message, "DingDong ×10", MessageBoxButtons.OK, MessageBoxIcon.Error);
		}
		finally
		{
			_busy = false;
			_btnSubscribe.Enabled = true;
			RefreshState();
		}
	}

	private void SetStatus(string text, Color color)
	{
		_lblFooter.ForeColor = color;
		_lblFooter.Text = text;
	}
}
