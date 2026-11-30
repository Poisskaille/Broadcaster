using System;
using System.Drawing;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;

namespace Broadcaster
{
    public class OptionsForm : Form
    {
        private sealed class SettingsPagePanel : Panel
        {
            public SettingsPagePanel()
            {
                DoubleBuffered = true;
                AutoScroll = true;
                Dock = DockStyle.Fill;
                Padding = new Padding(0);
                Margin = new Padding(0);
            }
        }

        // --- Onglet Général ---
        private readonly ComboBox _videoCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _audioCaptureCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _audioOutputCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TrackBar _volumeTrack = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10 };
        private readonly Label _volumeLabel = new Label { AutoSize = true };
        private readonly ComboBox _resolutionCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _captureFpsCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 225 };
        private static readonly int[] CaptureFpsPresets = { 0, 24, 25, 30, 50, 60, 90, 100, 120, 144, 165, 240 };
        private readonly CheckBox _previewVsyncCheck = new CheckBox { Text = "V-Sync (DX11)", AutoSize = true };

        private readonly ComboBox _screenCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _languageCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };

        private readonly Button _checkUpdateButton = new Button { Text = "Rechercher une mise à jour", AutoSize = true };
        private readonly Button _installUpdateButton = new Button { Text = "Installer la mise à jour", AutoSize = true, Visible = false };
        private UpdateInfo _availableUpdate;
        private bool _isInstallingUpdate;
        private readonly Button _openScreenshotsButton = new Button { Text = "Ouvrir le dossier des captures", AutoSize = true };
        private readonly Label _updateStatusLabel = new Label { AutoSize = true, MaximumSize = new Size(460, 0) };
        private Screen[] _orderedScreens;

        private static readonly (string Label, int Width, int Height)[] ResolutionPresets = new[]
        {
        ("1280 x 720 (HD)", 1280, 720),
        ("1920 x 1080 (Full HD)", 1920, 1080),
        ("2560 x 1440 (2K / QHD)", 2560, 1440),
        ("3840 x 2160 (4K UHD)", 3840, 2160),
};

        private DiscordPresenceSettings _discordSettings;
        private readonly DiscordPresenceService _discordService;
        private readonly Label _discordPresenceStatus = new Label { AutoSize = true, MaximumSize = new Size(570, 0), ForeColor = Color.DimGray };
        private readonly Button _discordPresenceButton = new Button { Text = "Discord Rich Presence...", AutoSize = true };
        private readonly Label _discordPresenceHint = new Label { Text = "Afficher le jeu sur Discord : mode manuel ou Nintendo via nxapi.", AutoSize = true, ForeColor = Color.DimGray };
        private readonly CheckBox _debugOverlayCheck = new CheckBox
        {
            Text = "Afficher la banderole de performances (CPU, GPU, FPS, débit)", AutoSize = true
        };
        private readonly CheckBox _preventSleepCheck = new CheckBox
        {
            Text = "Empêcher la mise en veille pendant la capture", AutoSize = true
        };
        private readonly Label _interpolationLabel = new Label
        {
            Text = "Interpolation GPU (expérimental) :", AutoSize = true
        };
        private readonly ComboBox _interpolationCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 240
        };
        private readonly Label _interpolationHint = new Label
        {
            Text = "Génère jusqu’à quatre images intermédiaires par image HDMI. Limité par les Hz de l’écran ; peut ajouter de la latence et des artefacts. La capture reste native.",
            ForeColor = Color.DimGray, AutoSize = true, MaximumSize = new Size(605, 0)
        };
        private readonly Label _debugOverlayHint = new Label
        {
            Text = "Banderole discrète en haut de la fenêtre vidéo, sans effet sur le flux HDMI.\n" +
                   "Les métriques indisponibles sont signalées.",
            ForeColor = Color.DimGray, AutoSize = true
        };
        private readonly CheckBox _autoReloadCheck = new CheckBox
        {
            Text = "Relancer automatiquement la capture 3 s après le démarrage (corrige le décalage du son)",
            AutoSize = true
        };
        private readonly CheckBox _enableClipsCheck = new CheckBox
        {
            Text = "Activer les clips des dernières secondes", AutoSize = true
        };
        private readonly NumericUpDown _clipDurationInput = new NumericUpDown
        {
            Minimum = 5, Maximum = 120, Increment = 5, Width = 70
        };
        private readonly Label _clipDurationLabel = new Label { Text = "Durée du clip (secondes) :", AutoSize = true };
        private readonly Label _clipFpsLabel = new Label { Text = "FPS cible du clip :", AutoSize = true };
        private readonly Label _clipQualityLabel = new Label { Text = "Qualité JPEG du clip :", AutoSize = true };
        private readonly ComboBox _clipQualityCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 140
        };
        private static readonly int[] ClipQualityPresets = { 70, 85, 95 };
        private readonly ComboBox _clipFpsCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 90
        };
        private static readonly int[] ClipFpsPresets = { 15, 20, 24, 25, 30, 50, 60 };
        private readonly Label _clipInfoLabel = new Label
        {
            Text = "AVI MJPEG à la résolution choisie dans Général (jusqu'à 4K).\n" +
                   "FPS cible : selon les performances du PC ; les grands clips utilisent de la RAM.\n" +
                   "La fenêtre doit rester visible et non recouverte (son Windows si disponible).",
            AutoSize = true, ForeColor = Color.DimGray
        };
        private readonly Button _openClipsButton = new Button { Text = "Ouvrir le dossier des clips", AutoSize = true };
        private readonly Button _keyBindingsButton = new Button { Text = "Raccourcis clavier...", AutoSize = true };
        private KeyBindings _bindings;
        private readonly CheckBox _debugLogCaptureCheck = new CheckBox
        {
            Text = "Journaliser la session vidéo et le choix des modes de capture", AutoSize = true
        };
        private readonly CheckBox _debugLogFrameGenCheck = new CheckBox
        {
            Text = "Journaliser la génération d'image / interpolation GPU", AutoSize = true
        };
        private readonly CheckBox _debugLogDiscordCheck = new CheckBox
        {
            Text = "Journaliser Discord Rich Presence", AutoSize = true
        };
        private readonly Label _debugLogsHint = new Label
        {
            Text = @"Les logs de debug écrivent dans %APPDATA%\Broadcaster\frame-generation.log." + Environment.NewLine +
                   "Par défaut tout est désactivé pour éviter les écritures inutiles.",
            AutoSize = true,
            ForeColor = Color.DimGray,
            MaximumSize = new Size(620, 0)
        };
        private readonly Button _openDebugFolderButton = new Button
        {
            Text = "Ouvrir le dossier des logs", AutoSize = true
        };
        private readonly Button _clearDebugLogsButton = new Button
        {
            Text = "Vider les logs", AutoSize = true
        };
        private readonly ComboBox _chromaDebugCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 560
        };
        private readonly NumericUpDown _postGainInput = new NumericUpDown
        {
            Minimum = 1, Maximum = AppConfig.MaxPostGain, Value = 10, Width = 90, Increment = 1
        };
        private readonly Label _debugGpuStatus = new Label
        {
            AutoSize = true, MaximumSize = new Size(615, 0), ForeColor = Color.DimGray
        };

        // --- Onglet Vidéo ---
        private readonly ComboBox _profileCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Button _newProfileButton = new Button { Text = "Nouveau profil...", AutoSize = true };
        private readonly Button _renameProfileButton = new Button { Text = "Renommer...", AutoSize = true };
        private readonly Button _deleteProfileButton = new Button { Text = "Supprimer", AutoSize = true };
        private readonly Label _colorUnavailableLabel = new Label
        {
            Text = "Sélectionne une source vidéo et clique sur Appliquer une première fois pour pouvoir régler la couleur.",
            AutoSize = true,
            MaximumSize = new Size(600, 0),
            ForeColor = Color.DarkRed,
            Visible = false
        };

        private readonly CheckBox _noSignalEnabledCheck = new CheckBox
        {
            Text = "Afficher l'image en l'absence de signal (10s)",
            AutoSize = true
        };

        private class ColorRow
        {
            public VideoProcAmpProperty Property;
            public readonly TrackBar Track = new TrackBar { TickStyle = TickStyle.BottomRight };
            public readonly Label ValueLabel = new Label { AutoSize = true };
            public bool Supported;
            public int OriginalValue;
            public VideoProcAmpRange Range;
        }

        private readonly ColorRow _brightnessRow = new ColorRow { Property = VideoProcAmpProperty.Brightness };
        private readonly ColorRow _contrastRow = new ColorRow { Property = VideoProcAmpProperty.Contrast };
        private readonly ColorRow _hueRow = new ColorRow { Property = VideoProcAmpProperty.Hue };
        private readonly ColorRow _saturationRow = new ColorRow { Property = VideoProcAmpProperty.Saturation };

        // --- Traitement GPU / qualité de la source, stockés par profil personnalisé ---
        // A single master switch to bypass all optional GPU effects without
        // resetting any of their saved per-profile settings.
        private readonly CheckBox _gpuEnhancementsEnabled = new CheckBox
        {
            Appearance = Appearance.Button,
            Text = "Améliorations GPU : activées",
            TextAlign = ContentAlignment.MiddleCenter,
            Width = 245,
            Height = 30,
            FlatStyle = FlatStyle.System
        };
        private readonly CheckBox _sharpenEnabled = new CheckBox { Text = "Activer la netteté (DirectX 11 / masque flou)", AutoSize = true };
        private readonly TrackBar _sharpenAmount = new TrackBar { Minimum = -100, Maximum = 100, TickFrequency = 20, Width = 375 };
        private readonly Label _sharpenValue = new Label { AutoSize = true };
        private readonly ComboBox _antiAliasingCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 210
        };
        private readonly ComboBox _chromaCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 280
        };
        private readonly ComboBox _upscalingCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 385
        };
        private readonly CheckBox _debandEnabled = new CheckBox
        {
            Text = "Activer le debanding (dégradés plus lisses)", AutoSize = true
        };
        private readonly TrackBar _debandStrength = new TrackBar
        {
            Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 365
        };
        private readonly Label _debandValue = new Label { AutoSize = true };
        private readonly TrackBar _restorationTrack = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 365 };
        private readonly Label _restorationValue = new Label { AutoSize = true };
        private readonly TrackBar _deblockTrack = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 365 };
        private readonly TrackBar _deringTrack = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 365 };
        private readonly Label _deblockValue = new Label { AutoSize = true };
        private readonly Label _deringValue = new Label { AutoSize = true };
        private readonly Button _repairPreset = new Button { Text = "Repair Before Enhance", AutoSize = false };
        private readonly Button _extremePreset = new Button { Text = "Extreme", AutoSize = false };
        private readonly Button _nv12Preset = new Button { Text = "Fidélité", AutoSize = false };
        private sealed class SourceChoice
        {
            public string Value { get; }
            public string Label { get; }
            public SourceChoice(string value, string label) { Value = value; Label = label; }
            public override string ToString() => Label;
        }
        private static void AddChoices(ComboBox combo, params string[] values)
        {
            combo.Items.Clear();
            foreach (string value in values)
                combo.Items.Add(new SourceChoice(value, Localization.T(value)));
        }
        private static string SelectedChoice(ComboBox combo) =>
            (combo.SelectedItem as SourceChoice)?.Value ?? "Auto";
        private static void SelectChoice(ComboBox combo, string saved)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if ((combo.Items[i] as SourceChoice)?.Value == saved)
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
            combo.SelectedIndex = 0;
        }
        private readonly ComboBox _sourceFormatCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        private readonly ComboBox _yuvMatrixCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        private readonly ComboBox _yuvRangeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        private readonly Button _showCaptureModes = new Button { Text = "Modes de la carte...", Width = 165 };
        private readonly Label _sourceFormatStatus = new Label { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(615, 0) };
        private readonly System.Windows.Forms.Timer _videoFpsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        private bool _updatingVideoUi;
        private int _previousProfileIndex = -1;

        private readonly Panel _tabStrip = new Panel { Location = new Point(10, 10), Size = new Size(680, 40), Margin = new Padding(0), Padding = new Padding(0) };
        private readonly Panel _pageHost = new Panel { Location = new Point(10, 50), Size = new Size(680, 615), Margin = new Padding(0), Padding = new Padding(0) };
        private readonly SettingsPagePanel _generalPage = new SettingsPagePanel { AutoScroll = false };
        private readonly SettingsPagePanel _videoPage = new SettingsPagePanel();
        private readonly SettingsPagePanel _extrasPage = new SettingsPagePanel();
        private readonly SettingsPagePanel _discordPage = new SettingsPagePanel();
        private readonly SettingsPagePanel _debugPage = new SettingsPagePanel();
        private readonly SettingsPagePanel _customPage = new SettingsPagePanel();
        private readonly RadioButton _generalTabButton = new RadioButton { Appearance = Appearance.Button, Text = "Général", AutoSize = false, Width = 74, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
        private readonly RadioButton _videoTabButton = new RadioButton { Appearance = Appearance.Button, Text = "Vidéo", AutoSize = false, Width = 68, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
        private readonly RadioButton _extrasTabButton = new RadioButton { Appearance = Appearance.Button, Text = "Extras", AutoSize = false, Width = 68, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
        private readonly RadioButton _discordTabButton = new RadioButton { Appearance = Appearance.Button, Text = "Discord", AutoSize = false, Width = 72, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
        private readonly RadioButton _debugTabButton = new RadioButton { Appearance = Appearance.Button, Text = "Debug", AutoSize = false, Width = 66, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
        private readonly RadioButton _customTabButton = new RadioButton { Appearance = Appearance.Button, Text = "Custom", AutoSize = false, Width = 72, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
        private RadioButton[] _pageButtons;
        private SettingsPagePanel[] _pagePanels;

        private readonly ComboBox _themeCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 325, MaxDropDownItems = 12 };
        private readonly OptionsThemeStyler _themeStyler = new OptionsThemeStyler();
        private string SelectedTheme => _themeCombo.SelectedIndex >= 0 && _themeCombo.SelectedIndex < OptionsThemeStyler.ThemeIds.Length
            ? OptionsThemeStyler.ThemeIds[_themeCombo.SelectedIndex] : "Light";

        private readonly Button _okButton = new Button { Text = "Appliquer", DialogResult = DialogResult.OK };
        private readonly Button _cancelButton = new Button { Text = "Annuler", DialogResult = DialogResult.Cancel };
        private readonly PictureBox _backgroundPreview = new PictureBox
        {
            BorderStyle = BorderStyle.FixedSingle,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Black
        };
        private readonly Button _chooseBackgroundButton = new Button { Text = "Choisir une image...", AutoSize = true };
        private readonly Button _clearBackgroundButton = new Button { Text = "Retirer l'image", AutoSize = true };

        public AppConfig ResultConfig { get; private set; }

        private readonly AppConfig _initialConfig;
        private readonly CaptureSession _captureSession;
        private bool _colorTabAvailable;
        private DeviceColorProfileSet _profileSet;
        // Les profils doivent rester accessibles quand la capture ne démarre pas.
        // La sélection de la carte dans Général est la référence ; ne pas dépendre
        // uniquement de CaptureSession.ActiveVideoSymbolicLink (null après Stop()).
        private string ProfileDeviceLink =>
            (_videoCombo.SelectedItem as VideoDeviceInfo)?.SymbolicLink ??
            _captureSession?.ActiveVideoSymbolicLink ?? _initialConfig.VideoSymbolicLink;
        private string ProfileDeviceName =>
            (_videoCombo.SelectedItem as VideoDeviceInfo)?.FriendlyName ??
            _captureSession?.ActiveVideoFriendlyName ?? "Broadcaster";



        public OptionsForm(AppConfig currentConfig, CaptureSession captureSession, DiscordPresenceService discordService = null)
        {
            _initialConfig = currentConfig;
            _discordService = discordService;
            _discordSettings = (currentConfig.DiscordPresence ?? new DiscordPresenceSettings()).Clone();
            _bindings = currentConfig.Bindings.Clone();
            _captureSession = captureSession;

            Text = "Options - Broadcaster";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(700, 715);

            BuildLayout();
            PopulateLanguageCombo();
            PopulateResolutionCombo();
            PopulateCaptureFpsCombo();
            _previewVsyncCheck.Checked = _initialConfig.PreviewVsync;
            PopulateScreenCombo();
            PopulateDevices();
            PopulateColorTab();
            RefreshVideoEditors();
            _debugLogCaptureCheck.Checked = _initialConfig.DebugLogCaptureSession;
            _debugLogFrameGenCheck.Checked = _initialConfig.DebugLogFrameGeneration;
            _debugLogDiscordCheck.Checked = _initialConfig.DebugLogDiscordPresence;
            int diagnostic = Math.Max(0, Math.Min(AppConfig.MaxVideoDiagnostic, _initialConfig.DebugChromaView));
            _postGainInput.Value = AppConfig.ClampPostGain(diagnostic >= AppConfig.PostGainMode
                ? diagnostic - AppConfig.PostGainMode + 1 : _initialConfig.DebugPostGain);
            _chromaDebugCombo.SelectedIndex = Math.Min(AppConfig.PostGainMode, diagnostic);
            _postGainInput.Enabled = diagnostic >= AppConfig.PostGainMode;
            Localization.TranslateControls(this);
            _themeStyler.Apply(this, SelectedTheme);
            Shown += (s, e) => _themeStyler.Apply(this, SelectedTheme);
            _themeCombo.SelectedIndexChanged += (s, e) => _themeStyler.Apply(this, SelectedTheme);
            AcceptButton = _okButton;
            CancelButton = _cancelButton;

            _okButton.Click += OkButton_Click;
            FormClosing += OptionsForm_FormClosing;
            _videoCombo.SelectedIndexChanged += (s, e) =>
            {
                SavePreviousProfileVideoSettings();
                _previousProfileIndex = -1;
                PopulateColorTab();
                RefreshVideoEditors();
            };
            _profileCombo.SelectedIndexChanged += (s, e) =>
            {
                SavePreviousProfileVideoSettings();
                ApplySelectedProfileToUI();
            };
            _newProfileButton.Click += (s, e) => CreateNewProfile();
            _renameProfileButton.Click += (s, e) => RenameSelectedProfile();
            _deleteProfileButton.Click += (s, e) => DeleteSelectedProfile();
            _videoFpsTimer.Tick += (s, e) => { UpdateActiveVideoStatus(); UpdateDiscordStatus(); UpdateGpuDebugStatus(); };
            UpdateDiscordStatus();
            _showCaptureModes.Click += (s, e) => ShowCaptureModes();
            _videoFpsTimer.Start();
            FormClosed += (s, e) => { _videoFpsTimer.Stop(); _videoFpsTimer.Dispose(); };
        }

        private void UpdateDiscordStatus()
        {
            _discordPresenceStatus.Text = Localization.T("Statut Discord :") + " " +
                (string.IsNullOrWhiteSpace(_discordService?.Status) ? Localization.T("Désactivé") : _discordService.Status);
        }

        private void ShowCaptureModes()
        {
            var modes = _captureSession?.AvailableVideoModes;
            if (modes == null || modes.Count == 0)
            {
                MessageBox.Show(this, Localization.T("Lance une capture avant de consulter les modes annoncés par la carte."),
                    Localization.T("Modes vidéo"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var dialog = new CaptureModesDialog(modes.ToList(), _captureSession.ActiveVideoMode))
                dialog.ShowDialog(this);
        }

        private void UpdateActiveVideoStatus()
        {
            string current = _captureSession?.ActiveSourceFormat;
            double measured = _captureSession?.MeasuredGpuFps ?? 0;
            _sourceFormatStatus.Text = Localization.T("Format actif : ") +
                (string.IsNullOrEmpty(current) ? "—" : current) +
                (measured > 0 ? Localization.T("\nRendu DirectX 11 : ") + measured.ToString("0.0") +
                    Localization.T(" FPS mesurés") : Localization.T("\nRendu EVR / FPS non mesurés")) +
                (string.IsNullOrEmpty(_captureSession?.ActiveVideoWarning) ? "" :
                    "\n" + _captureSession.ActiveVideoWarning);
        }

        private void BuildLayout()
        {
            _pageButtons = new[] { _generalTabButton, _videoTabButton, _extrasTabButton, _discordTabButton, _customTabButton, _debugTabButton };
            _pagePanels = new[] { _generalPage, _videoPage, _extrasPage, _discordPage, _customPage, _debugPage };

            int x = 0;
            for (int i = 0; i < _pageButtons.Length; i++)
            {
                var button = _pageButtons[i];
                if (button == _debugTabButton)
                {
                    button.Location = new Point(_tabStrip.ClientSize.Width - button.Width, 8);
                    button.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                }
                else
                {
                    button.Location = new Point(x, 8);
                    button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                }
                button.FlatStyle = FlatStyle.Flat;
                button.Margin = new Padding(0);
                button.Padding = new Padding(0);
                button.TabStop = false;
                int index = i;
                button.CheckedChanged += (s, e) =>
                {
                    if (((RadioButton)s).Checked) ShowPage(index);
                };
                _tabStrip.Controls.Add(button);
                x += button.Width + 4;
            }

            _pageHost.BorderStyle = BorderStyle.None;
            foreach (var page in _pagePanels)
            {
                page.Location = new Point(0, 0);
                page.Size = _pageHost.ClientSize;
                page.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
                page.Visible = false;
                _pageHost.Controls.Add(page);
            }

            BuildExtrasTab(_extrasPage);
            BuildGeneralTab(_generalPage);
            BuildVideoTab(_videoPage);
            BuildDiscordTab(_discordPage);
            BuildDebugTab(_debugPage);
            BuildCustomTab(_customPage);

            _okButton.Location = new Point(510, 680);
            _cancelButton.Location = new Point(600, 680);

            Controls.Add(_tabStrip);
            Controls.Add(_pageHost);
            Controls.Add(_okButton);
            Controls.Add(_cancelButton);

            ShowPage(0);
            _generalTabButton.Checked = true;
        }

        private void ShowPage(int index)
        {
            if (_pagePanels == null || _pageButtons == null) return;
            index = Math.Max(0, Math.Min(index, _pagePanels.Length - 1));
            for (int i = 0; i < _pagePanels.Length; i++)
            {
                bool selected = i == index;
                _pagePanels[i].Visible = selected;
                if (_pageButtons[i].Checked != selected) _pageButtons[i].Checked = selected;
            }
        }

        private void BuildCustomTab(Panel page)
        {
            var heading = new Label { Text = "Apparence des options", AutoSize = true, Location = new Point(15, 20) };
            var themeLabel = new Label { Text = "Thème de l’interface :", AutoSize = true, Location = new Point(15, 62) };
            _themeCombo.Location = new Point(15, 87);
            _themeCombo.Items.AddRange(new object[] {
                Localization.T("Windows clair"), Localization.T("Windows sombre"), "Broadcaster",
                Localization.T("Graphite"), Localization.T("Bleu nuit"), Localization.T("Gris ardoise clair"),
                Localization.T("Sable"), Localization.T("Vert forêt"), "Windows XP (Luna)",
                "The Legend of Zelda", "Cyberpunk 2077", "Minecraft", "Elden Ring", "DOOM", "Halo", "Portal", "Red Dead Redemption 2", "Monster Hunter", "Skyrim" });
            string saved = OptionsThemeStyler.Normalize(_initialConfig.OptionsTheme);
            _themeCombo.SelectedIndex = Math.Max(0, Array.IndexOf(OptionsThemeStyler.ThemeIds, saved));
            var info = new Label
            {
                Text = "Le thème Broadcaster reprend les couleurs de la barre de volume : anthracite et bleu cyan.",
                AutoSize = true, MaximumSize = new Size(605, 0), ForeColor = Color.DimGray,
                Location = new Point(15, 130)
            };
            var hint = new Label
            {
                Text = "Aperçu immédiat. Enregistre le thème seul sans relancer la capture, ou utilise Appliquer pour toutes les options.",
                AutoSize = true, MaximumSize = new Size(605, 0), ForeColor = Color.DimGray,
                Location = new Point(15, 180)
            };
            var save = new Button { Text = "Enregistrer le thème", AutoSize = true, Location = new Point(15, 240) };
            var status = new Label { AutoSize = true, MaximumSize = new Size(605, 0), Location = new Point(15, 285) };
            save.Click += (s, e) =>
            {
                if (AppConfig.TrySaveOptionsTheme(SelectedTheme, out string error))
                {
                    _initialConfig.OptionsTheme = SelectedTheme;
                    status.Text = Localization.T("Thème enregistré.");
                }
                else
                    MessageBox.Show(this, Localization.T("Impossible d'enregistrer les options :") + " " + error,
                        "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            _themeCombo.SelectedIndexChanged += (s, e) => status.Text = "";
            page.Controls.AddRange(new Control[] { heading, themeLabel, _themeCombo, info, hint, save, status });
        }

        private void BuildDebugTab(Panel page)
        {
            page.AutoScroll = true;
            var title = new Label
            {
                Text = "Activer uniquement les journaux utiles au diagnostic.",
                AutoSize = true,
                Location = new Point(15, 18)
            };
            _debugLogCaptureCheck.Location = new Point(15, 58);
            _debugLogFrameGenCheck.Location = new Point(15, 92);
            _debugLogDiscordCheck.Location = new Point(15, 126);
            _debugLogsHint.Location = new Point(35, 165);
            _openDebugFolderButton.Location = new Point(15, 235);
            _clearDebugLogsButton.Location = new Point(225, 235);
            _chromaDebugCombo.Items.AddRange(new object[]
            {
                Localization.T("Désactivé — rendu normal"),
                Localization.T("Comparaison A/B — gauche Standard / droite Guidé (même image)"),
                Localization.T("Différences amplifiées ×8 — noir = identique, clair = différent"),
                "A/B pipeline complet — gauche référence / droite profil actif",
                "Différence pipeline complet ×8 — noir = identique",
                "A/B zoom ×2 — même zone centrale (référence / traité)",
                "TEST DX11 — écran rouge forcé",
                "TEST DX11 — négatif",
                "TEST DX11 — flou fort (81 échantillons)",
                "Différence pipeline complet ×32",
                "TEST DX11 — niveaux de gris",
                "Amplification du rendu traité ×1 à ×500 (expérimental)"
            });
            var chromaDebugTitle = new Label
            {
                Text = "Diagnostic vidéo (actif après Appliquer) :",
                AutoSize = true, Location = new Point(15, 290)
            };
            _chromaDebugCombo.Location = new Point(35, 316);
            var chromaDebugInfo = new Label
            {
                Text = "Chroma seul : autres filtres désactivés (NV12/P010). Pipeline complet : garde le profil GPU actif, compare la même image à la conversion standard + bilinéaire. Tous les diagnostics coupent temporairement l'interpolation.",
                AutoSize = true, MaximumSize = new Size(610, 0),
                ForeColor = Color.DimGray, Location = new Point(35, 351)
            };
            var postGainLabel = new Label { Text = "Multiplicateur (×) :", AutoSize = true, Location = new Point(35, 415) };
            _postGainInput.Location = new Point(190, 411);
            var postGainHint = new Label
            {
                Text = "×1 = rendu traité normal. ×500 = différence signée fortement amplifiée. Peut saturer les couleurs ; réservé aux tests.",
                AutoSize = true, MaximumSize = new Size(610, 0), ForeColor = Color.DimGray,
                Location = new Point(35, 445)
            };
            _chromaDebugCombo.SelectedIndexChanged += (s, e) =>
                _postGainInput.Enabled = _chromaDebugCombo.SelectedIndex == AppConfig.PostGainMode;
            page.Controls.Add(postGainLabel);
            page.Controls.Add(_postGainInput);
            page.Controls.Add(postGainHint);
            var gpuStatusTitle = new Label
            {
                Text = "Pipeline vidéo réellement actif :",
                AutoSize = true, Location = new Point(15, 505)
            };
            _debugGpuStatus.Location = new Point(35, 533);
            UpdateGpuDebugStatus();
            page.Controls.Add(chromaDebugTitle);
            page.Controls.Add(_chromaDebugCombo);
            page.Controls.Add(chromaDebugInfo);
            page.Controls.Add(gpuStatusTitle);
            page.Controls.Add(_debugGpuStatus);
            _openDebugFolderButton.Click += (s, e) => OpenDebugFolder();
            _clearDebugLogsButton.Click += (s, e) => ClearDebugLogs();
            page.Controls.Add(title);
            page.Controls.Add(_debugLogCaptureCheck);
            page.Controls.Add(_debugLogFrameGenCheck);
            page.Controls.Add(_debugLogDiscordCheck);
            page.Controls.Add(_debugLogsHint);
            page.Controls.Add(_openDebugFolderButton);
            page.Controls.Add(_clearDebugLogsButton);
            var sections = CreateOptionSections(page, 10, "Journaux", "Tests vidéo", "Pipeline actif");
            foreach (Control control in new Control[] { title, _debugLogCaptureCheck, _debugLogFrameGenCheck,
                _debugLogDiscordCheck, _debugLogsHint, _openDebugFolderButton, _clearDebugLogsButton })
                MoveOptionControl(control, sections[0], 0);
            foreach (Control control in new Control[] { chromaDebugTitle, _chromaDebugCombo, chromaDebugInfo,
                postGainLabel, _postGainInput, postGainHint }) MoveOptionControl(control, sections[1], -272);
            MoveOptionControl(gpuStatusTitle, sections[2], -487);
            MoveOptionControl(_debugGpuStatus, sections[2], -487);
        }

        private void UpdateGpuDebugStatus()
        {
            _debugGpuStatus.Text = _captureSession?.ActiveGpuPipelineStatus ?? "Aucune capture en cours";
        }

        private void BuildDiscordTab(Panel page)
        {
            page.AutoScroll = true;
            var title = new Label
            {
                Text = "Présence Discord",
                Font = new Font(Font, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(15, 18)
            };
            _discordPresenceHint.Location = new Point(15, 52);
            _discordPresenceButton.Location = new Point(15, 95);
            _discordPresenceStatus.Location = new Point(15, 143);
            var saveHint = new Label
            {
                Text = "Les paramètres Discord sont enregistrés dès la validation de leur fenêtre, sans redémarrer la capture.",
                AutoSize = true,
                MaximumSize = new Size(600, 0),
                ForeColor = Color.DimGray,
                Location = new Point(15, 200)
            };
            _discordPresenceButton.Click += (s, e) => OpenDiscordSettings();
            page.Controls.AddRange(new Control[]
            {
                title, _discordPresenceHint, _discordPresenceButton, _discordPresenceStatus, saveHint
            });
        }

        private void OpenDiscordSettings()
        {
            using (var dialog = new DiscordPresenceOptionsForm(_discordSettings))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                // Independent immediate save: no need to apply all Options.
                if (!AppConfig.TrySaveDiscordPresence(dialog.Result, out string saveError))
                {
                    MessageBox.Show(this,
                        Localization.T("Impossible de sauvegarder la présence Discord :") + " " + saveError,
                        "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                _discordSettings = dialog.Result.Clone();
                _initialConfig.DiscordPresence = _discordSettings.Clone();
                _discordService?.Apply(_discordSettings);
                UpdateDiscordStatus();
            }
        }

        private void OpenDebugFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = FrameGenerationDebugLog.LogDirectory,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    Localization.F("Impossible d'ouvrir le dossier des logs : {0}", ex.Message),
                    "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ClearDebugLogs()
        {
            if (MessageBox.Show(this,
                    Localization.T("Supprimer le journal de debug et sa sauvegarde ?"),
                    "Broadcaster", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            if (!FrameGenerationDebugLog.TryClearLogs(out int deleted, out string error))
            {
                MessageBox.Show(this,
                    Localization.F("Impossible de vider les logs : {0}", error),
                    "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            MessageBox.Show(this,
                Localization.F("Fichiers de logs supprimés : {0}", deleted),
                "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void PopulateLanguageCombo()
        {
            _languageCombo.Items.Clear();
            foreach (string name in Localization.LanguageNames)
                _languageCombo.Items.Add(Localization.T(name));

            int index = Array.IndexOf(Localization.LanguageCodes,
                Localization.NormalizeMode(_initialConfig.Language));
            _languageCombo.SelectedIndex = index >= 0 ? index : 0;
        }

        private void PopulateScreenCombo()
        {
            var all = Screen.AllScreens;
            var primary = Array.Find(all, s => s.Primary);
            var others = Array.FindAll(all, s => !s.Primary);
            Array.Sort(others, (a, b) => a.Bounds.X.CompareTo(b.Bounds.X)); // gauche à droite

            _orderedScreens = new Screen[all.Length];
            _orderedScreens[0] = primary ?? all[0];
            Array.Copy(others, 0, _orderedScreens, 1, others.Length);

            _screenCombo.Items.Clear();
            for (int i = 0; i < _orderedScreens.Length; i++)
            {
                var s = _orderedScreens[i];
                string suffix = s.Primary ? Localization.T(" (Principal)") : "";
                _screenCombo.Items.Add($"{Localization.T("Écran")} {i + 1}{suffix} - {s.Bounds.Width}x{s.Bounds.Height}");
            }

            int match = Array.FindIndex(_orderedScreens, s => s.DeviceName == _initialConfig.DisplayDeviceName);
            _screenCombo.SelectedIndex = match >= 0 ? match : 0;
        }

        private void BuildExtrasTab(Panel page)
        {
            page.AutoScroll = true;
            var label = new Label
            {
                Text = Localization.T("Image affichée quand aucun signal n’est reçu depuis 10 secondes :"),
                AutoSize = true,
                Location = new Point(15, 15)
            };

            //_backgroundPreview.Location = new Point(15, 45);
            //_backgroundPreview.Size = new Size(320, 180);

            //_chooseBackgroundButton.Location = new Point(350, 45);
            //_clearBackgroundButton.Location = new Point(350, 80);

            //_chooseBackgroundButton.Click += (s, e) => ChooseBackgroundImage();
            //_clearBackgroundButton.Click += (s, e) => ClearBackgroundImage();

            //_noSignalEnabledCheck.Location = new Point(15, 240);
            //_noSignalEnabledCheck.Checked = _initialConfig.NoSignalDetectionEnabled;

            _autoReloadCheck.Location = new Point(15, 15);
            _autoReloadCheck.Checked = _initialConfig.AutoReloadOnStart;

            _keyBindingsButton.Location = new Point(15, 45);
            _keyBindingsButton.Click += (s, e) => OpenKeyBindings();

            _checkUpdateButton.Location = new Point(15, 80);
            _checkUpdateButton.Click += (s, e) => CheckForUpdate();

            _updateStatusLabel.Location = new Point(225, 80);
            _updateStatusLabel.MaximumSize = new Size(420, 65);
            _updateStatusLabel.Text = Localization.F("Version actuelle : {0}", UpdateChecker.CurrentVersion);

            _installUpdateButton.Location = new Point(15, 120);
            _installUpdateButton.Click += async (s, e) => await InstallAvailableUpdateAsync();

            _openScreenshotsButton.Location = new Point(15, 165);
            _openScreenshotsButton.Click += (s, e) => OpenScreenshotsFolder();

            _enableClipsCheck.Location = new Point(15, 211);
            _enableClipsCheck.Checked = _initialConfig.ClipsEnabled;
            _enableClipsCheck.CheckedChanged += (s, e) => RefreshClipControls();
            _clipDurationLabel.Location = new Point(35, 246);
            _clipDurationInput.Location = new Point(220, 242);
            _clipDurationInput.Value = Math.Max(5, Math.Min(120, _initialConfig.ClipDurationSeconds));
            _clipFpsLabel.Location = new Point(35, 277);
            _clipFpsCombo.Location = new Point(220, 273);
            foreach (int value in ClipFpsPresets) _clipFpsCombo.Items.Add(value + " FPS");
            int fpsIndex = Array.IndexOf(ClipFpsPresets, _initialConfig.ClipTargetFps);
            _clipFpsCombo.SelectedIndex = fpsIndex >= 0 ? fpsIndex : 4;
            _clipQualityLabel.Location = new Point(35, 310);
            _clipQualityCombo.Location = new Point(220, 305);
            foreach (int value in ClipQualityPresets) _clipQualityCombo.Items.Add(value + "%");
            int qualityIndex = Array.IndexOf(ClipQualityPresets, _initialConfig.ClipJpegQuality);
            _clipQualityCombo.SelectedIndex = qualityIndex >= 0 ? qualityIndex : 1;
            _clipInfoLabel.Location = new Point(35, 342);
            _openClipsButton.Location = new Point(15, 399);
            _openClipsButton.Click += (s, e) => OpenClipsFolder();
            _debugOverlayCheck.Location = new Point(15, 446);
            _debugOverlayCheck.Checked = _initialConfig.ShowDebugOverlay;
            _debugOverlayHint.Location = new Point(35, 474);
            _preventSleepCheck.Location = new Point(15, 513);
            _preventSleepCheck.Checked = _initialConfig.PreventSleepWhileCapturing;
            _interpolationLabel.Location = new Point(15, 549);
            _interpolationCombo.Location = new Point(255, 545);
            _interpolationCombo.Items.AddRange(new object[] {
                Localization.T("Désactivé (FPS natifs)"),
                "×2", "×3", "×4", "×5"
            });
            _interpolationCombo.SelectedIndex = AppConfig.InterpolationFactor(_initialConfig.FrameInterpolation) - 1;
            _interpolationHint.Location = new Point(35, 579);
            page.Controls.AddRange(new Control[] {
                _enableClipsCheck, _clipDurationLabel, _clipDurationInput,
                _clipFpsLabel, _clipFpsCombo, _clipQualityLabel, _clipQualityCombo,
                _clipInfoLabel, _openClipsButton,
                _debugOverlayCheck, _debugOverlayHint,
                _preventSleepCheck
            });
            RefreshClipControls();



            // Desactivation de la feature du background automatique
            //page.Controls.Add(label);
            //page.Controls.Add(_backgroundPreview);
            //page.Controls.Add(_chooseBackgroundButton);
            //page.Controls.Add(_clearBackgroundButton);
            //page.Controls.Add(_noSignalEnabledCheck);
            page.Controls.Add(_autoReloadCheck);
            page.Controls.Add(_keyBindingsButton);
            page.Controls.Add(_checkUpdateButton);
            page.Controls.Add(_installUpdateButton);
            page.Controls.Add(_updateStatusLabel);
            page.Controls.Add(_openScreenshotsButton);

            var sections = CreateOptionSections(page, 10, "Application", "Clips / captures", "Performances");
            foreach (Control control in new Control[] { _autoReloadCheck, _keyBindingsButton, _checkUpdateButton,
                _installUpdateButton, _updateStatusLabel }) MoveOptionControl(control, sections[0], 0);
            foreach (Control control in new Control[] { _enableClipsCheck, _clipDurationLabel, _clipDurationInput,
                _clipFpsLabel, _clipFpsCombo, _clipQualityLabel, _clipQualityCombo, _clipInfoLabel, _openClipsButton })
                MoveOptionControl(control, sections[1], -195);
            _openScreenshotsButton.Location = new Point(15, 250);
            MoveOptionControl(_openScreenshotsButton, sections[1], 0);
            foreach (Control control in new Control[] { _debugOverlayCheck, _debugOverlayHint, _preventSleepCheck })
                MoveOptionControl(control, sections[2], -430);
            RefreshBackgroundPreview();
        }

        private void RefreshClipControls()
        {
            bool enabled = _enableClipsCheck.Checked;
            _clipDurationLabel.Visible = enabled;
            _clipDurationInput.Visible = enabled;
            _clipFpsLabel.Visible = enabled;
            _clipFpsCombo.Visible = enabled;
            _clipQualityLabel.Visible = enabled;
            _clipQualityCombo.Visible = enabled;
            _clipInfoLabel.Visible = enabled;
        }

        private void OpenClipsFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo {
                    FileName = ReplayClipRecorder.GetClipsFolder(), UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, Localization.F("Impossible d'ouvrir le dossier des clips : {0}", ex.Message),
                    "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenScreenshotsFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = ScreenshotStore.GetFolder(),
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    Localization.F("Impossible d'ouvrir le dossier des captures : {0}", ex.Message),
                    "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenKeyBindings()
        {
            using (var form = new KeyBindingsForm(_bindings))
            {
                if (form.ShowDialog(this) == DialogResult.OK)
                    _bindings = form.Result;
            }
        }

        private async void CheckForUpdate()
        {
            _availableUpdate = null;
            _installUpdateButton.Visible = false;
            _checkUpdateButton.Enabled = false;
            _updateStatusLabel.Text = Localization.T("Recherche en cours...");

            try
            {
                var info = await UpdateChecker.CheckAsync();

                if (!info.IsNewer)
                {
                    _updateStatusLabel.Text = Localization.F("Application à jour (version {0}).", UpdateChecker.CurrentVersion);
                }
                else if (string.IsNullOrWhiteSpace(info.DownloadUrl))
                {
                    _updateStatusLabel.Text = Localization.F("Version {0} disponible, mais aucune archive ZIP n'est jointe à la release.", info.LatestVersion);
                }
                else
                {
                    _availableUpdate = info;
                    _updateStatusLabel.Text = Localization.F("Nouvelle version {0} disponible ! (actuelle : {1})", info.LatestVersion, UpdateChecker.CurrentVersion);
                    _installUpdateButton.Text = Localization.F("Mettre à jour vers {0}", info.LatestVersion);
                    _installUpdateButton.Visible = true;
                }
            }
            catch (Exception ex)
            {
                _updateStatusLabel.Text = Localization.F("Impossible de vérifier : {0}", ex.Message);
            }
            finally
            {
                if (!IsDisposed)
                    _checkUpdateButton.Enabled = true;
            }
        }

        private async System.Threading.Tasks.Task InstallAvailableUpdateAsync()
        {
            UpdateInfo info = _availableUpdate;
            if (_isInstallingUpdate || info == null || !info.IsNewer)
                return;

            if (MessageBox.Show(this,
                Localization.F("Installer Broadcaster {0} depuis GitHub ?\n\nFichier : {1}\n\nL'application se fermera, ses fichiers seront remplacés, puis elle redémarrera. Les paramètres utilisateur seront conservés.", info.LatestVersion, info.AssetName),
                Localization.T("Mise à jour de Broadcaster"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            _isInstallingUpdate = true;
            _checkUpdateButton.Enabled = false;
            _installUpdateButton.Enabled = false;
            _okButton.Enabled = false;
            _cancelButton.Enabled = false;
            _updateStatusLabel.Text = Localization.T("Téléchargement de la mise à jour...");

            try
            {
                var progress = new Progress<int>(percent =>
                {
                    if (!IsDisposed)
                        _updateStatusLabel.Text = Localization.F("Téléchargement : {0}%", percent);
                });

                await UpdateInstaller.PrepareAndLaunchAsync(info, progress);
                _updateStatusLabel.Text = Localization.T("Téléchargement terminé. Fermeture pour installation...");
                _isInstallingUpdate = false;
                // Le script attendra la fermeture effective (libération de Broadcaster.exe).
                Application.Exit();
            }
            catch (Exception ex)
            {
                _updateStatusLabel.Text = Localization.F("Mise à jour impossible : {0}", ex.Message);
                MessageBox.Show(this, Localization.F("La mise à jour n'a pas été installée :\n{0}", ex.Message),
                    "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _isInstallingUpdate = false;
                if (!IsDisposed)
                {
                    _checkUpdateButton.Enabled = true;
                    _installUpdateButton.Enabled = true;
                    _okButton.Enabled = true;
                    _cancelButton.Enabled = true;
                }
            }
        }

        private void RefreshBackgroundPreview()
        {
            _backgroundPreview.Image?.Dispose();
            _backgroundPreview.Image = BackgroundImageStore.LoadDetachedCopy(); // null si le fichier n'existe pas, pas de souci

            _clearBackgroundButton.Enabled = BackgroundImageStore.Exists();
        }

        private void ChooseBackgroundImage()
        {
            using (var dialog = new OpenFileDialog
            {
                Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
                Title = Localization.T("Choisir une image de fond")
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    try
                    {
                        BackgroundImageStore.SetFrom(dialog.FileName);
                        RefreshBackgroundPreview();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, Localization.F("Impossible de charger cette image : {0}", ex.Message),
                            "SwitchViewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }
        }

        private void ClearBackgroundImage()
        {
            BackgroundImageStore.Clear();
            RefreshBackgroundPreview();
        }

        private void BuildGeneralTab(Panel page)
        {
            var screenLabel = new Label { Text = "Écran (plein écran) :", AutoSize = true, Location = new Point(15, 15) };
            _screenCombo.Location = new Point(15, 38);
            _screenCombo.Width = 300;

            var resolutionLabel = new Label { Text = "Résolution :", AutoSize = true, Location = new Point(15, 75) };
            _resolutionCombo.Location = new Point(15, 98);
            _resolutionCombo.Width = 250;

            var captureFpsLabel = new Label { Text = "FPS de capture (carte HDMI) :", AutoSize = true, Location = new Point(302, 75) };
            _captureFpsCombo.Location = new Point(302, 98);
            _previewVsyncCheck.Location = new Point(540, 100);
            var vsyncHint = new ToolTip();
            vsyncHint.SetToolTip(_previewVsyncCheck,
                Localization.T("Supprime le tearing mais peut limiter les FPS de l’aperçu à la fréquence de l’écran."));
            var volumeTitle = new Label { Text = "Volume :", AutoSize = true, Location = new Point(15, 135) };
            _volumeTrack.Location = new Point(15, 158);
            _volumeTrack.Width = 320;
            _volumeTrack.ValueChanged += (s, e) => _volumeLabel.Text = $"{_volumeTrack.Value}%";
            _volumeLabel.Location = new Point(345, 165);

            var videoLabel = new Label { Text = "Source de capture vidéo :", AutoSize = true, Location = new Point(15, 200) };
            _videoCombo.Location = new Point(15, 223);
            _videoCombo.Width = 405;

            var audioCaptureLabel = new Label { Text = "Capture audio (si distincte de la vidéo)", AutoSize = true, Location = new Point(15, 260) };
            _audioCaptureCombo.Location = new Point(15, 283);
            _audioCaptureCombo.Width = 405;

            var audioOutputLabel = new Label { Text = "Sortie audio :", AutoSize = true, Location = new Point(15, 320) };
            _audioOutputCombo.Location = new Point(15, 343);
            _audioOutputCombo.Width = 405;

            var languageLabel = new Label { Text = "Langue de l'application :", AutoSize = true, Location = new Point(15, 385) };
            _languageCombo.Location = new Point(15, 408);

            page.Controls.AddRange(new Control[]
            {
        languageLabel, _languageCombo,
        screenLabel, _screenCombo,
        resolutionLabel, _resolutionCombo, captureFpsLabel, _captureFpsCombo, _previewVsyncCheck,
        volumeTitle, _volumeTrack, _volumeLabel,
        videoLabel, _videoCombo,
        audioCaptureLabel, _audioCaptureCombo,
        audioOutputLabel, _audioOutputCombo
            });
        }

        // Each section owns its controls for its entire lifetime. Switching sections
        // only changes visibility: no capture restart, no profile save/reload.
        private Panel[] CreateOptionSections(Panel parent, int top, params string[] captions)
        {
            parent.AutoScroll = false;
            parent.AutoScrollMinSize = Size.Empty;
            var strip = new Panel { Location = new Point(12, top), Size = new Size(650, 32),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            var host = new Panel { Location = new Point(0, top + 36),
                Size = new Size(parent.ClientSize.Width, Math.Max(1, parent.ClientSize.Height - top - 36)),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            var sections = new Panel[captions.Length];
            var buttons = new RadioButton[captions.Length];
            int width = (650 - (captions.Length - 1) * 4) / captions.Length;
            for (int i = 0; i < captions.Length; i++)
            {
                var section = new SettingsPagePanel { Dock = DockStyle.Fill, Visible = false };
                sections[i] = section;
                host.Controls.Add(section);
                var button = new RadioButton { Appearance = Appearance.Button, Text = captions[i],
                    AutoSize = false, Size = new Size(width, 28), Location = new Point(i * (width + 4), 0),
                    TextAlign = ContentAlignment.MiddleCenter, FlatStyle = FlatStyle.Flat };
                buttons[i] = button;
                strip.Controls.Add(button);
                int index = i;
                button.CheckedChanged += (sender, args) =>
                {
                    if (!button.Checked) return;
                    for (int j = 0; j < sections.Length; j++) sections[j].Visible = j == index;
                    sections[index].BringToFront();
                };
            }
            parent.Controls.Add(host);
            parent.Controls.Add(strip);
            buttons[0].Checked = true;
            return sections;
        }

        private static void MoveOptionControl(Control control, Panel destination, int offsetY)
        {
            // Controls are created before theming; preserve their configuration and bindings.
            var location = control.Location;
            destination.Controls.Add(control);
            control.Location = new Point(location.X, location.Y + offsetY);
        }

        private void BuildVideoTab(Panel page)
        {
            var profileLabel = new Label { Text = "Profil :", AutoSize = true, Location = new Point(15, 18) };
            _profileCombo.Location = new Point(65, 15);
            _profileCombo.Width = 220;
            _newProfileButton.Location = new Point(295, 14);
            _renameProfileButton.Location = new Point(410, 14);

            _colorUnavailableLabel.Location = new Point(15, 48);

            _renameProfileButton.Location = new Point(410, 14);
            _deleteProfileButton.Location = new Point(520, 14);

            var sections = CreateOptionSections(page, 268, "Source HDMI", "Couleurs", "Restauration", "Contours", "Scaling / FPS");
            var sourcePage = sections[0];
            var colorPage = sections[1];
            var repairPage = sections[2];
            var edgePage = sections[3];
            var scalingPage = sections[4];
            int y = 15;
            BuildColorRow(colorPage, _brightnessRow, "Luminosité :", ref y);
            BuildColorRow(colorPage, _contrastRow, "Contraste :", ref y);
            BuildColorRow(colorPage, _hueRow, "Teinte :", ref y);
            BuildColorRow(colorPage, _saturationRow, "Saturation :", ref y);

            // Global GPU effect bypass: the underlying effects remain configured.
            // It does not stop D3D11/YUV conversion or change the capture format.
            var masterGpuGroup = new GroupBox
            {
                Text = "Post-traitement GPU",
                Location = new Point(12, 88), Size = new Size(635, 72)
            };
            _gpuEnhancementsEnabled.Location = new Point(14, 24);
            _gpuEnhancementsEnabled.CheckedChanged += (s, e) => RefreshVideoEditors();
            masterGpuGroup.Controls.Add(_gpuEnhancementsEnabled);
            masterGpuGroup.Controls.Add(new Label
            {
                Text = "Coupe les filtres sans effacer leurs réglages (la conversion vidéo reste active).",
                AutoSize = true, MaximumSize = new Size(350, 0),
                Location = new Point(272, 23), ForeColor = Color.DimGray
            });
            page.Controls.Add(masterGpuGroup);

            // Presets are global to the video profile, not to the restoration page.
            var presetsGroup = new GroupBox
            {
                Text = "Presets vidéo", Location = new Point(12, 164), Size = new Size(635, 98)
            };
            var presetButtons = new[] { _nv12Preset, _extremePreset, _repairPreset };
            var presetDescriptions = new[]
            {
                "Préserve les détails et réduit les artefacts avec une netteté modérée.",
                "Reconstruction poussée des contours et des couleurs. Coût GPU élevé.",
                "Nettoie le signal et les couleurs avant une netteté légère."
            };
            for (int i = 0; i < presetButtons.Length; i++)
            {
                int x = 14 + i * 205;
                presetButtons[i].Location = new Point(x, 20);
                presetButtons[i].Size = new Size(196, 27);
                presetsGroup.Controls.Add(presetButtons[i]);
                presetsGroup.Controls.Add(new Label
                {
                    Text = presetDescriptions[i], AutoSize = false,
                    Location = new Point(x, 50), Size = new Size(196, 44),
                    ForeColor = Color.DimGray, TextAlign = ContentAlignment.TopCenter
                });
            }
            page.Controls.Add(presetsGroup);

            var gpuGroup = new GroupBox { Text = "Netteté / traitement DirectX 11", Location = new Point(12, 12), Size = new Size(635, 115) };
            _sharpenEnabled.Location = new Point(14, 25);
            var sharpenLabel = new Label { Text = "Douceur / netteté :", AutoSize = true, Location = new Point(14, 73) };
            _sharpenAmount.Location = new Point(165, 54);
            _sharpenValue.Location = new Point(555, 73);
            _sharpenEnabled.CheckedChanged += (s, e) => RefreshVideoEditors();
            _sharpenAmount.ValueChanged += (s, e) => _sharpenValue.Text = _sharpenAmount.Value + " %";
            gpuGroup.Controls.AddRange(new Control[] { _sharpenEnabled, sharpenLabel, _sharpenAmount, _sharpenValue });
            edgePage.Controls.Add(gpuGroup);

            // Anti-aliasing écran, après conversion YUV -> RGB, avant sharpen.
            // Ce choix n'affecte PAS le format ou la fréquence des samples HDMI.
            var aaGroup = new GroupBox { Text = "Anti-aliasing DirectX 11", Location = new Point(12, 137), Size = new Size(635, 83) };
            aaGroup.Controls.Add(new Label { Text = "Mode :", AutoSize = true, Location = new Point(14, 26) });
            _antiAliasingCombo.Location = new Point(165, 22);
            _antiAliasingCombo.Items.Add(new SourceChoice("Off", Localization.T("Désactivé")));
            _antiAliasingCombo.Items.Add(new SourceChoice("FXAA", Localization.T("FXAA — rapide")));
            _antiAliasingCombo.Items.Add(new SourceChoice("SMAA", Localization.T("SMAA adapté — contours précis")));
            aaGroup.Controls.Add(_antiAliasingCombo);
            aaGroup.Controls.Add(new Label
            {
                Text = "FXAA : 1 passe GPU. SMAA : plusieurs passes ; plus coûteux en 4K/120 FPS.",
                AutoSize = true, Location = new Point(14, 56), ForeColor = Color.DimGray
            });
            edgePage.Controls.Add(aaGroup);

            // Traitements indépendants du format natif : Standard conserve le rendu
            // actuel, Bicubic/Adaptive ne modifient que l'interpolation chromatique.
            var cleanupGroup = new GroupBox { Text = "Reconstruction chromatique / Debanding", Location = new Point(12, 169), Size = new Size(635, 140) };
            cleanupGroup.Controls.Add(new Label { Text = "Reconstruction chromatique :", AutoSize = true, Location = new Point(14, 27) });
            _chromaCombo.Location = new Point(220, 23);
            _chromaCombo.Width = 390;
            _chromaCombo.Items.Add(new SourceChoice("Standard", Localization.T("Standard (actuel)")));
            _chromaCombo.Items.Add(new SourceChoice("Bicubic", Localization.T("Bicubique (qualité)")));
            _chromaCombo.Items.Add(new SourceChoice("Adaptive", Localization.T("Adaptatif (contours)")));
            _chromaCombo.Items.Add(new SourceChoice("LumaGuided", Localization.T("Guidé par la luminance (NV12/P010)")));
            _chromaCombo.Items.Add(new SourceChoice("ChromaUltra", "Ultra 5×5 — reconstruction NV12/P010"));
            _chromaCombo.Items.Add(new SourceChoice("ChromaRepair", "Repair — NV12/P010 sans extrapolation"));
            cleanupGroup.Controls.Add(_chromaCombo);
            cleanupGroup.Controls.Add(new Label
            {
                Text = "Guide luminance : limite le débordement des couleurs sur les bords NV12 ; coût GPU supérieur.",
                AutoSize = true, Location = new Point(14, 49), MaximumSize = new Size(600, 0), ForeColor = Color.DimGray
            });
            _debandEnabled.Location = new Point(14, 80);
            _debandEnabled.CheckedChanged += (s, e) => RefreshVideoEditors();
            cleanupGroup.Controls.Add(_debandEnabled);
            cleanupGroup.Controls.Add(new Label { Text = "Intensité :", AutoSize = true, Location = new Point(14, 112) });
            _debandStrength.Location = new Point(165, 96);
            _debandStrength.ValueChanged += (s, e) => _debandValue.Text = _debandStrength.Value + " %";
            _debandValue.Location = new Point(555, 112);
            cleanupGroup.Controls.AddRange(new Control[] { _debandStrength, _debandValue });
            var scalingGroup = new GroupBox { Text = "Super Resolution / Scaling GPU", Location = new Point(12, 12), Size = new Size(635, 140) };
            scalingGroup.Controls.Add(new Label { Text = "Algorithme de redimensionnement :", AutoSize = true, Location = new Point(14, 25) });
            _upscalingCombo.Location = new Point(14, 52);
            _upscalingCombo.Width = 590;
            _upscalingCombo.Items.Add(new SourceChoice("Bilinear", "Bilinéaire (rapide / ancien rendu)"));
            _upscalingCombo.Items.Add(new SourceChoice("CatmullRom", "Catmull-Rom (qualité / anti-halos)"));
            _upscalingCombo.Items.Add(new SourceChoice("AdaptiveSharp", Localization.T("Catmull-Rom + netteté adaptative (RCAS-like)")));
            _upscalingCombo.Items.Add(new SourceChoice("EdgeDirected", "Contours adaptatifs — reconstruction spatiale"));
            _upscalingCombo.Items.Add(new SourceChoice("ReconstructionUltra", "Ultra — reconstruction même en 1080p natif"));
            _upscalingCombo.Items.Add(new SourceChoice("ReconstructionExtreme", "Extreme — contours et détails (GPU lourd)"));
            _upscalingCombo.Items.Add(new SourceChoice("SuperCatmull2", "Super Resolution — Catmull-Rom x2"));
            _upscalingCombo.Items.Add(new SourceChoice("SuperEdge133", "Super Resolution — contours x1.33"));
            _upscalingCombo.Items.Add(new SourceChoice("SuperEdge2", "Super Resolution — contours x2"));
            _upscalingCombo.Items.Add(new SourceChoice("SuperLanczos2", "Super Resolution — Lanczos2 x2"));
            scalingGroup.Controls.Add(_upscalingCombo);
            scalingGroup.Controls.Add(new Label { Text = "Super Resolution : reconstruction interne x1.33 ou x2, puis adaptation à l’écran. Fonctionne aussi en 1080p natif. Algorithmes Broadcaster, pas le logiciel Lossless Scaling / LS1.", AutoSize = true, MaximumSize = new Size(595, 0), Location = new Point(14, 86), ForeColor = Color.DimGray });
            scalingPage.Controls.Add(scalingGroup);
            colorPage.Controls.Add(cleanupGroup);

            var fpsGroup = new GroupBox { Text = "Génération d’images / fluidité", Location = new Point(12, 158), Size = new Size(635, 145) };
            _interpolationLabel.Location = new Point(14, 25);
            _interpolationCombo.Location = new Point(255, 21);
            _interpolationHint.Location = new Point(14, 60);
            _interpolationHint.MaximumSize = new Size(595, 0);
            fpsGroup.Controls.AddRange(new Control[] { _interpolationLabel, _interpolationCombo, _interpolationHint });
            scalingPage.Controls.Add(fpsGroup);

            var sourceGroup = new GroupBox { Text = "Qualité de la source HDMI", Location = new Point(12, 12), Size = new Size(635, 240) };
            AddChoices(_sourceFormatCombo, "Auto", "YUY2", "UYVY", "NV12", "RGB32", "P010", "MJPEG", "H264", "HEVC");
            AddChoices(_yuvMatrixCombo, "Auto", "BT.709", "BT.601");
            AddChoices(_yuvRangeCombo, "Auto", "Limited", "Full");
            sourceGroup.Controls.Add(new Label { Text = "Format de capture :", Location = new Point(14, 25), AutoSize = true });
            _sourceFormatCombo.Location = new Point(180, 21);
            _showCaptureModes.Location = new Point(370, 20);
            sourceGroup.Controls.Add(_showCaptureModes);
            sourceGroup.Controls.Add(_sourceFormatCombo);
            sourceGroup.Controls.Add(new Label { Text = "Matrice YUV → RGB :", Location = new Point(14, 58), AutoSize = true });
            _yuvMatrixCombo.Location = new Point(180, 54);
            sourceGroup.Controls.Add(_yuvMatrixCombo);
            sourceGroup.Controls.Add(new Label { Text = "Plage YUV :", Location = new Point(14, 91), AutoSize = true });
            _yuvRangeCombo.Location = new Point(180, 87);
            sourceGroup.Controls.Add(_yuvRangeCombo);
            _sourceFormatStatus.Location = new Point(14, 119);
            UpdateActiveVideoStatus();
            sourceGroup.Controls.Add(_sourceFormatStatus);
            sourcePage.Controls.Add(sourceGroup);
            var restorationGroup = new GroupBox { Text = "Restauration vidéo (GPU) — V17", Location = new Point(12, 12), Size = new Size(635, 225) };
            restorationGroup.Controls.Add(new Label { Text = "Réduction du bruit (0 = désactivé)", AutoSize = true, Location = new Point(14, 25) });
            _restorationTrack.Location = new Point(14, 47);
            _restorationValue.Location = new Point(395, 62);
            _restorationTrack.ValueChanged += (s,e) => _restorationValue.Text = _restorationTrack.Value + " %";
            restorationGroup.Controls.Add(new Label { Text = "Deblocking adaptatif — réduction des blocs", AutoSize = true, Location = new Point(14, 92) });
            _deblockTrack.Location = new Point(14, 111);
            _deblockValue.Location = new Point(395, 126);
            _deblockTrack.ValueChanged += (s,e) => _deblockValue.Text = _deblockTrack.Value + " %";
            restorationGroup.Controls.Add(new Label { Text = "Deringing — réduction des halos faibles", AutoSize = true, Location = new Point(14, 158) });
            _deringTrack.Location = new Point(14, 177);
            _deringValue.Location = new Point(395, 192);
            _deringTrack.ValueChanged += (s,e) => _deringValue.Text = _deringTrack.Value + " %";
            _nv12Preset.Click += (s,e) =>
            {
                _gpuEnhancementsEnabled.Checked = true;
                SelectChoice(_chromaCombo, "LumaGuided");
                SelectChoice(_antiAliasingCombo, "Off");
                SelectChoice(_upscalingCombo, "EdgeDirected");
                _restorationTrack.Value = 35;
                _deblockTrack.Value = 55;
                _deringTrack.Value = 40;
                _debandEnabled.Checked = false;
                _sharpenEnabled.Checked = true;
                _sharpenAmount.Value = 15;
                RefreshVideoEditors();
            };
            _extremePreset.Click += (s,e) =>
            {
                _gpuEnhancementsEnabled.Checked = true;
                SelectChoice(_chromaCombo, "ChromaUltra");
                SelectChoice(_antiAliasingCombo, "Off");
                SelectChoice(_upscalingCombo, "ReconstructionExtreme");
                _restorationTrack.Value = 10;
                _deblockTrack.Value = 15;
                _deringTrack.Value = 10;
                _debandEnabled.Checked = false;
                _sharpenEnabled.Checked = false;
                _sharpenAmount.Value = 0;
                RefreshVideoEditors();
            };
            _repairPreset.Click += (s,e) =>
            {
                _gpuEnhancementsEnabled.Checked = true;
                SelectChoice(_chromaCombo, "ChromaRepair");
                SelectChoice(_antiAliasingCombo, "Off");
                SelectChoice(_upscalingCombo, "CatmullRom");
                _restorationTrack.Value = 40;
                _deblockTrack.Value = 30;
                _deringTrack.Value = 35;
                _debandEnabled.Checked = false;
                _sharpenEnabled.Checked = true;
                _sharpenAmount.Value = 12;
                RefreshVideoEditors();
            };
            restorationGroup.Controls.AddRange(new Control[] { _restorationTrack, _restorationValue,
                _deblockTrack, _deblockValue, _deringTrack, _deringValue });
            repairPage.Controls.Add(restorationGroup);

            page.Controls.Add(profileLabel);
            page.Controls.Add(_profileCombo);
            page.Controls.Add(_newProfileButton);
            page.Controls.Add(_renameProfileButton);
            page.Controls.Add(_colorUnavailableLabel);
            page.Controls.Add(_deleteProfileButton);
        }

        private void PopulateCaptureFpsCombo()
        {
            _captureFpsCombo.Items.Clear();
            foreach (int rate in CaptureFpsPresets)
                _captureFpsCombo.Items.Add(rate == 0 ? Localization.T("Auto (maximum disponible)") : rate + " FPS");
            int index = Array.IndexOf(CaptureFpsPresets, _initialConfig.CaptureTargetFps);
            _captureFpsCombo.SelectedIndex = index >= 0 ? index : 0;
        }

        private void PopulateResolutionCombo()
        {
            _resolutionCombo.Items.Clear();
            foreach (var preset in ResolutionPresets)
                _resolutionCombo.Items.Add(preset.Label);

            int matchIndex = Array.FindIndex(ResolutionPresets,
                p => p.Width == _initialConfig.Width && p.Height == _initialConfig.Height);

            if (matchIndex < 0)
            {
                // Valeur qui ne correspond à aucun preset (config éditée à la main, par ex.) :
                // on l'affiche telle quelle plutôt que de la remplacer silencieusement.
                _resolutionCombo.Items.Add($"{_initialConfig.Width} x {_initialConfig.Height}{Localization.T(" (personnalisé)")}");
                matchIndex = _resolutionCombo.Items.Count - 1;
            }

            _resolutionCombo.SelectedIndex = matchIndex;
        }

        private void BuildColorRow(Panel page, ColorRow row, string labelText, ref int y)
        {
            var label = new Label { Text = labelText, AutoSize = true, Location = new Point(15, y) };
            row.Track.Location = new Point(120, y - 5);
            row.Track.Width = 400;
            row.ValueLabel.Location = new Point(530, y);

            // Live preview : quand l'utilisateur bouge un curseur (profil éditable),
            // on pousse la valeur directement sur le matériel, immédiatement.
            row.Track.ValueChanged += (s, e) =>
            {
                row.ValueLabel.Text = row.Track.Value.ToString();
                if (row.Supported && row.Track.Enabled && !_updatingVideoUi)
                    _captureSession?.VideoProcAmp?.TrySet(row.Property, row.Range.Snap(row.Track.Value));
            };

            page.Controls.Add(label);
            page.Controls.Add(row.Track);
            page.Controls.Add(row.ValueLabel);

            y += 38;
        }

        private void PopulateColorTab()
        {
            string deviceLink = ProfileDeviceLink;
            bool deviceReady = !string.IsNullOrEmpty(deviceLink);
            bool isRunningOnSelectedDevice = deviceReady &&
                string.Equals(_captureSession?.ActiveVideoSymbolicLink, deviceLink, StringComparison.Ordinal);
            var procAmp = isRunningOnSelectedDevice ? _captureSession?.VideoProcAmp : null;
            _colorTabAvailable = procAmp != null;

            // Les profils et réglages GPU ne dépendent PAS du support matériel
            // de IAMVideoProcAmp (qui manque sur plusieurs cartes HDMI).
            _profileCombo.Enabled = deviceReady;
            _newProfileButton.Enabled = deviceReady;
            _renameProfileButton.Enabled = false;
            _deleteProfileButton.Enabled = false;
            _colorUnavailableLabel.Visible = !deviceReady || !_colorTabAvailable;
            _colorUnavailableLabel.Text = !deviceReady
                ? Localization.T("Sélectionne une source vidéo et clique une première fois sur Appliquer pour créer ses profils.")
                : Localization.T("Curseurs matériels indisponibles sur cette carte. Les réglages de netteté et de source restent accessibles.");

            if (!deviceReady)
            {
                foreach (var row in new[] { _brightnessRow, _contrastRow, _hueRow, _saturationRow })
                {
                    row.Supported = false;
                    row.Track.Enabled = false;
                    row.ValueLabel.Text = "N/A";
                }
                return;
            }

            if (_colorTabAvailable)
            {
                _captureSession.CancelPendingColorCorrection();
                SetupRowsRanges();
            }
            else
            {
                foreach (var row in new[] { _brightnessRow, _contrastRow, _hueRow, _saturationRow })
                {
                    row.Supported = false;
                    row.Track.Enabled = false;
                    row.ValueLabel.Text = "N/A";
                }
            }

            _profileSet = (isRunningOnSelectedDevice ? _captureSession.EnsureFactoryColorProfile() : null)
                ?? DeviceColorProfileStore.Load(deviceLink)
                ?? DeviceColorProfileStore.EnsureFactoryProfileExists(
                    deviceLink, ProfileDeviceName, new ColorProfile());

            _previousProfileIndex = -1;
            _profileCombo.Items.Clear();
            if (_profileSet == null) return;
            foreach (var profile in _profileSet.Profiles)
                _profileCombo.Items.Add(profile.IsDefault ? Localization.T("Par défaut") : profile.Name);

            if (_profileCombo.Items.Count == 0) return;
            int index = _profileSet.Profiles.FindIndex(p => p.Name == _profileSet.ActiveProfileName);
            _profileCombo.SelectedIndex = index >= 0 ? index : 0;
            ApplySelectedProfileToUI();
        }

        private void SetupRowsRanges()
        {
            var procAmp = _captureSession.VideoProcAmp;
            SetupRowRange(_brightnessRow, procAmp);
            SetupRowRange(_contrastRow, procAmp);
            SetupRowRange(_hueRow, procAmp);
            SetupRowRange(_saturationRow, procAmp);
        }

        private void SetupRowRange(ColorRow row, VideoProcAmpControl procAmp)
        {
            if (procAmp == null || !procAmp.TryGetRange(row.Property, out var range))
            {
                row.Supported = false;
                row.Track.Enabled = false;
                row.ValueLabel.Text = "N/A";
                return;
            }

            row.Supported = false;
            row.Range = range;
            row.Track.Minimum = range.Min;
            row.Track.Maximum = range.Max;
            row.Track.TickFrequency = Math.Max(1, (range.Max - range.Min) / 10);

            // Snapshot de la valeur RÉELLEMENT présente sur le matériel à l'ouverture,
            // pour pouvoir tout restaurer si l'utilisateur annule.
            row.OriginalValue = procAmp.TryGet(row.Property, out var current) && current >= range.Min && current <= range.Max ? current : range.SafeDefault;
            row.Supported = true;
        }

        private void ApplySelectedProfileToUI()
        {
            if (_profileSet == null || _profileCombo.SelectedIndex < 0 || _profileCombo.SelectedIndex >= _profileSet.Profiles.Count) return;

            var profile = _profileSet.Profiles[_profileCombo.SelectedIndex];
            bool editable = !profile.IsDefault;
            _renameProfileButton.Enabled = editable;
            _deleteProfileButton.Enabled = editable;

            _updatingVideoUi = true;
            SetRowValue(_brightnessRow, profile.ResolveHardwareColor(_brightnessRow.Property, _brightnessRow.Range), editable);
            SetRowValue(_contrastRow, profile.ResolveHardwareColor(_contrastRow.Property, _contrastRow.Range), editable);
            SetRowValue(_hueRow, profile.ResolveHardwareColor(_hueRow.Property, _hueRow.Range), editable);
            SetRowValue(_saturationRow, profile.ResolveHardwareColor(_saturationRow.Property, _saturationRow.Range), editable);
            _gpuEnhancementsEnabled.Checked = editable && profile.GpuEnhancementsEnabled;
            _sharpenEnabled.Checked = editable && profile.SharpenEnabled;
            _sharpenAmount.Value = Clamp(profile.SharpenAmount, -100, 100);
            SelectChoice(_antiAliasingCombo, profile.AntiAliasingMode ?? "Off");
            SelectChoice(_chromaCombo, profile.ChromaUpsamplingMode ?? "Standard");
            SelectChoice(_upscalingCombo, profile.UpscalingFilter ?? "CatmullRom");
            _debandEnabled.Checked = editable && profile.DebandEnabled;
            _debandStrength.Value = Clamp(profile.DebandStrength, 0, 100);
            _restorationTrack.Value = Clamp(profile.RestorationStrength, 0, 100);
            _deblockTrack.Value = Clamp(profile.DeblockStrength, 0, 100);
            _deringTrack.Value = Clamp(profile.DeringStrength, 0, 100);
            SelectChoice(_sourceFormatCombo, profile.SourceFormat);
            SelectChoice(_yuvMatrixCombo, profile.YuvMatrix);
            SelectChoice(_yuvRangeCombo, profile.YuvRange);
            _updatingVideoUi = false;
            _previousProfileIndex = _profileCombo.SelectedIndex;
            RefreshVideoEditors();
        }

        private void SavePreviousProfileVideoSettings()
        {
            if (_updatingVideoUi || _profileSet == null || _previousProfileIndex < 0 ||
                _previousProfileIndex >= _profileSet.Profiles.Count) return;
            var p = _profileSet.Profiles[_previousProfileIndex];
            if (p.IsDefault) return;
            p.GpuEnhancementsEnabled = _gpuEnhancementsEnabled.Checked;
            p.SharpenEnabled = _sharpenEnabled.Checked;
            p.SharpenAmount = _sharpenAmount.Value;
            p.AntiAliasingMode = SelectedChoice(_antiAliasingCombo);
            p.ChromaUpsamplingMode = SelectedChoice(_chromaCombo);
            p.UpscalingFilter = SelectedChoice(_upscalingCombo);
            p.DebandEnabled = _debandEnabled.Checked;
            p.DebandStrength = _debandStrength.Value;
            p.RestorationStrength = _restorationTrack.Value;
            p.DeblockStrength = _deblockTrack.Value;
            p.DeringStrength = _deringTrack.Value;
            p.SourceFormat = SelectedChoice(_sourceFormatCombo);
            p.YuvMatrix = SelectedChoice(_yuvMatrixCombo);
            p.YuvRange = SelectedChoice(_yuvRangeCombo);
        }

        private void RefreshVideoEditors()
        {
            bool editable = _profileSet != null && _profileCombo.SelectedIndex >= 0 &&
                !_profileSet.Profiles[_profileCombo.SelectedIndex].IsDefault;
            _gpuEnhancementsEnabled.Enabled = editable;
            _gpuEnhancementsEnabled.Text = Localization.T(_gpuEnhancementsEnabled.Checked
                ? "Améliorations GPU : activées"
                : "Améliorations GPU : désactivées");
            bool effectsEditable = editable && _gpuEnhancementsEnabled.Checked;
            _sharpenEnabled.Enabled = effectsEditable;
            _sharpenAmount.Enabled = effectsEditable && _sharpenEnabled.Checked;
            _antiAliasingCombo.Enabled = effectsEditable;
            _chromaCombo.Enabled = effectsEditable;
            _upscalingCombo.Enabled = effectsEditable;
            _restorationTrack.Enabled = effectsEditable;
            _deblockTrack.Enabled = effectsEditable;
            _deringTrack.Enabled = effectsEditable;
            _deblockValue.Text = _deblockTrack.Value + " %";
            _deringValue.Text = _deringTrack.Value + " %";
            _nv12Preset.Enabled = editable;
            _extremePreset.Enabled = editable;
            _repairPreset.Enabled = editable;
            _restorationValue.Text = _restorationTrack.Value + " %";
            _debandEnabled.Enabled = effectsEditable;
            _debandStrength.Enabled = effectsEditable && _debandEnabled.Checked;
            _debandValue.Text = _debandStrength.Value + " %";
            _sourceFormatCombo.Enabled = editable;
            _yuvMatrixCombo.Enabled = editable;
            _yuvRangeCombo.Enabled = editable;
            _sharpenValue.Text = _sharpenAmount.Value + " %";
        }

        private void DeleteSelectedProfile()
        {
            if (_profileSet == null || _profileCombo.SelectedIndex < 0) return;

            var profile = _profileSet.Profiles[_profileCombo.SelectedIndex];
            if (profile.IsDefault) return;

            var confirm = MessageBox.Show(this, Localization.F("Supprimer le profil \"{0}\" ?", profile.Name),
                "Broadcaster", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return;

            DeviceColorProfileStore.DeleteProfile(ProfileDeviceLink, profile);
            _previousProfileIndex = -1;

            int removedIndex = _profileCombo.SelectedIndex;
            _profileSet.Profiles.RemoveAt(removedIndex);
            _profileCombo.Items.RemoveAt(removedIndex);

            int defaultIndex = _profileSet.Profiles.FindIndex(p => p.IsDefault);
            _profileCombo.SelectedIndex = defaultIndex >= 0 ? defaultIndex : 0;
            ApplySelectedProfileToUI();
        }

        private void SetRowValue(ColorRow row, int value, bool editable)
        {
            if (!row.Supported) return;

            row.Track.Value = Clamp(value, row.Track.Minimum, row.Track.Maximum);
            row.ValueLabel.Text = row.Track.Value.ToString();
            row.Track.Enabled = editable; // "Par défaut" : lecture seule

            // Toujours poussé explicitement au matériel (ne PAS compter sur ValueChanged,
            // qui ne se déclenche pas si la valeur affichée était déjà la bonne).
            _captureSession.VideoProcAmp?.TrySet(row.Property, row.Track.Value);
        }

        private void CreateNewProfile()
        {
            if (_profileSet == null || _profileSet.Profiles.Count == 0) return;

            string name = PromptForText(Localization.T("Nouveau profil"), Localization.T("Nom du profil :"), Localization.T("Nouveau profil"));
            if (string.IsNullOrWhiteSpace(name)) return;

            if (_profileSet.Profiles.Any(p => p.Name == name))
            {
                MessageBox.Show(this, Localization.T("Un profil porte déjà ce nom."), "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var baseProfile = _profileSet.DefaultProfile ?? _profileSet.Profiles[0];
            var newProfile = baseProfile.Clone(name);
            SavePreviousProfileVideoSettings();
            _profileSet.Profiles.Add(newProfile);
            _profileCombo.Items.Add(newProfile.Name);
            _profileCombo.SelectedIndex = _profileCombo.Items.Count - 1; // déclenche ApplySelectedProfileToUI
        }

        private void RenameSelectedProfile()
        {
            if (_profileSet == null || _profileCombo.SelectedIndex < 0) return;

            var profile = _profileSet.Profiles[_profileCombo.SelectedIndex];
            if (profile.IsDefault) return;

            string newName = PromptForText(Localization.T("Renommer le profil"), Localization.T("Nouveau nom :"), profile.Name);
            if (string.IsNullOrWhiteSpace(newName) || newName == profile.Name) return;

            if (_profileSet.Profiles.Any(p => p.Name == newName))
            {
                MessageBox.Show(this, Localization.T("Un profil porte déjà ce nom."), "Broadcaster", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string oldName = profile.Name;
            profile.Name = newName;
            _profileCombo.Items[_profileCombo.SelectedIndex] = newName;

            DeviceColorProfileStore.RenameProfile(ProfileDeviceLink, oldName, profile);
            if (_profileSet.ActiveProfileName == oldName)
                _profileSet.ActiveProfileName = newName;
        }

        private string PromptForText(string title, string label, string initialValue)
        {
            using (var dialog = new Form
            {
                Text = title,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ClientSize = new Size(320, 110)
            })
            {
                var label1 = new Label { Text = label, AutoSize = true, Location = new Point(10, 10) };
                var textBox = new TextBox { Text = initialValue, Location = new Point(10, 35), Width = 290 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(140, 70) };
                var cancel = new Button { Text = Localization.T("Annuler"), DialogResult = DialogResult.Cancel, Location = new Point(220, 70) };

                dialog.Controls.AddRange(new Control[] { label1, textBox, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;

                return dialog.ShowDialog(this) == DialogResult.OK ? textBox.Text.Trim() : null;
            }
        }

        private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(max, value));

        private static void SelectCurrent(ComboBox combo, Func<object, bool> match)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (match(combo.Items[i]))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        private void PopulateDevices()
        {
            _videoCombo.Items.Clear();
            foreach (var device in MediaEngine.EnumerateVideoDevices())
                _videoCombo.Items.Add(device);

            _audioCaptureCombo.Items.Clear();
            _audioCaptureCombo.Items.Add(Localization.T("(Aucune - le device vidéo fournit déjà l'audio)"));
            foreach (var device in MediaEngine.EnumerateAudioCaptureDevices())
                _audioCaptureCombo.Items.Add(device);

            _audioOutputCombo.Items.Clear();
            _audioOutputCombo.Items.Add(Localization.T("(Périphérique par défaut du système)"));
            foreach (var device in MediaEngine.EnumerateAudioOutputDevices())
                _audioOutputCombo.Items.Add(device);

            SelectCurrent(_videoCombo, d => (d as VideoDeviceInfo)?.SymbolicLink == _initialConfig.VideoSymbolicLink);
            SelectCurrent(_audioCaptureCombo, d => (d as AudioCaptureDeviceInfo)?.FriendlyName == _initialConfig.AudioCaptureDeviceName);
            SelectCurrent(_audioOutputCombo, d => (d as AudioDeviceInfo)?.EndpointId == _initialConfig.AudioEndpointId);

            if (_videoCombo.Items.Count > 0 && _videoCombo.SelectedIndex < 0) _videoCombo.SelectedIndex = 0;
            if (_audioCaptureCombo.SelectedIndex < 0) _audioCaptureCombo.SelectedIndex = 0;
            if (_audioOutputCombo.SelectedIndex < 0) _audioOutputCombo.SelectedIndex = 0;

            _volumeTrack.Value = (int)Math.Round(_initialConfig.Volume * 100);
            _volumeLabel.Text = $"{_volumeTrack.Value}%";
        }

        private void OkButton_Click(object sender, EventArgs e)
        {
            if (!(_videoCombo.SelectedItem is VideoDeviceInfo selectedVideo))
            {
                MessageBox.Show(this, Localization.T("Aucune source vidéo sélectionnée."), "Broadcaster",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DialogResult = DialogResult.None;
                return;
            }

            var selectedAudioCapture = _audioCaptureCombo.SelectedItem as AudioCaptureDeviceInfo;
            var selectedAudioOutput = _audioOutputCombo.SelectedItem as AudioDeviceInfo;

            SavePreviousProfileVideoSettings();
            if (_profileSet != null && _profileCombo.SelectedIndex >= 0)
            {
                var profile = _profileSet.Profiles[_profileCombo.SelectedIndex];

                if (!profile.IsDefault)
                {
                    var rows = new[] { _brightnessRow, _contrastRow, _hueRow, _saturationRow };
                    foreach (var row in rows)
                        if (row.Supported)
                            profile.SetHardwareColor(row.Property, row.Range.Snap(row.Track.Value), row.Range);
                    if (rows.All(row => row.Supported)) profile.HardwareColorsConfirmed = true;
                    DeviceColorProfileStore.SaveProfile(ProfileDeviceLink, profile);
                }

                DeviceColorProfileStore.SetActiveProfile(ProfileDeviceLink, profile.Name);
                var savedProfile = DeviceColorProfileStore.Load(ProfileDeviceLink)?.ActiveProfile;
                if (savedProfile == null || !string.Equals(savedProfile.Name, profile.Name, StringComparison.Ordinal) ||
                    (!profile.IsDefault && System.Text.Json.JsonSerializer.Serialize(savedProfile) != System.Text.Json.JsonSerializer.Serialize(profile)))
                {
                    MessageBox.Show(this, "Le profil vidéo n’a pas été enregistré correctement. Vérifie le dossier AppData/Broadcaster/ColorProfiles.",
                        "Broadcaster — profil GPU", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    DialogResult = DialogResult.None;
                    return;
                }
            }

            int selectedWidth, selectedHeight;
            if (_resolutionCombo.SelectedIndex < ResolutionPresets.Length)
            {
                selectedWidth = ResolutionPresets[_resolutionCombo.SelectedIndex].Width;
                selectedHeight = ResolutionPresets[_resolutionCombo.SelectedIndex].Height;
            }
            else
            {
                // L'entrée "personnalisé" ajoutée dynamiquement est toujours restée sélectionnée
                // telle quelle : on garde la valeur d'origine, inchangée.
                selectedWidth = _initialConfig.Width;
                selectedHeight = _initialConfig.Height;
            }

            ResultConfig = new AppConfig
            {
                VideoSymbolicLink = selectedVideo.SymbolicLink,
                AudioCaptureDeviceName = selectedAudioCapture?.FriendlyName ?? "",
                AudioEndpointId = selectedAudioOutput?.EndpointId ?? "",
                Volume = _volumeTrack.Value / 100f,
                Width = selectedWidth,
                Height = selectedHeight,
                CaptureTargetFps = CaptureFpsPresets[Math.Max(0, _captureFpsCombo.SelectedIndex)],
                PreviewVsync = _previewVsyncCheck.Checked,
                ShowDebugOverlay = _debugOverlayCheck.Checked,
                PreventSleepWhileCapturing = _preventSleepCheck.Checked,
                DebugLogCaptureSession = _debugLogCaptureCheck.Checked,
                DebugLogFrameGeneration = _debugLogFrameGenCheck.Checked,
                DebugLogDiscordPresence = _debugLogDiscordCheck.Checked,
                DebugChromaView = _chromaDebugCombo.SelectedIndex == AppConfig.PostGainMode
                    ? AppConfig.PostGainMode + (int)_postGainInput.Value - 1 : Math.Max(0, _chromaDebugCombo.SelectedIndex),
                DebugPostGain = (int)_postGainInput.Value,
                FrameInterpolation = _interpolationCombo.SelectedIndex <= 0 ? "Off" : "X" + (_interpolationCombo.SelectedIndex + 1),
                DiscordPresence = _discordSettings.Clone(),
                DisplayDeviceName = _orderedScreens[_screenCombo.SelectedIndex].DeviceName,
                NoSignalDetectionEnabled = _noSignalEnabledCheck.Checked,
                AutoReloadOnStart = _autoReloadCheck.Checked,
                ClipsEnabled = _enableClipsCheck.Checked,
                ClipDurationSeconds = (int)_clipDurationInput.Value,
                ClipTargetFps = ClipFpsPresets[Math.Max(0, _clipFpsCombo.SelectedIndex)],
                ClipJpegQuality = ClipQualityPresets[Math.Max(0, _clipQualityCombo.SelectedIndex)],
                OptionsTheme = SelectedTheme,
                Language = Localization.LanguageCodes[Math.Max(0, _languageCombo.SelectedIndex)],
                Bindings = _bindings.Clone(),
            };
        }

        private void OptionsForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_isInstallingUpdate)
            {
                e.Cancel = true;
                return;
            }

            if (DialogResult != DialogResult.OK)
                RestoreOriginalColorValues();
        }

        private void RestoreOriginalColorValues()
        {
            var procAmp = _captureSession?.VideoProcAmp;
            if (procAmp == null) return;

            if (_brightnessRow.Supported) procAmp.TrySet(_brightnessRow.Property, _brightnessRow.OriginalValue);
            if (_contrastRow.Supported) procAmp.TrySet(_contrastRow.Property, _contrastRow.OriginalValue);
            if (_hueRow.Supported) procAmp.TrySet(_hueRow.Property, _hueRow.OriginalValue);
            if (_saturationRow.Supported) procAmp.TrySet(_saturationRow.Property, _saturationRow.OriginalValue);
        }
    }
}