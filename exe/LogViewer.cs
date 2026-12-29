// Visualizador de log do AutoWARP — janela WinForms leve (sem dependências externas).
// Abre pelo menu "Abrir log" ou clicando no aviso; mostra o autowarp.log com filtros,
// busca, cores por tipo de evento e atualização ao vivo.
// Código em subconjunto C# 5 para compilar também com o csc.exe do Windows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace AutoWarp
{
    internal sealed class LogForm : Form
    {
        const int MAX_LINES = 4000;
        const int CAT_ROT = 1;
        const int CAT_ERR = 2;
        const int CAT_SYS = 4;
        const int LVL_INFO = 0;
        const int LVL_ROT = 1;
        const int LVL_OK = 2;
        const int LVL_WARN = 3;
        const int LVL_ERR = 4;

        static readonly Color Bg = Color.FromArgb(24, 25, 29);
        static readonly Color Surface = Color.FromArgb(34, 36, 42);
        static readonly Color BgSel = Color.FromArgb(43, 49, 61);
        static readonly Color Border = Color.FromArgb(58, 60, 66);
        static readonly Color TextMain = Color.FromArgb(232, 234, 239);
        static readonly Color TextDim = Color.FromArgb(150, 154, 163);
        static readonly Color HintDim = Color.FromArgb(112, 116, 126);
        static readonly Color Accent = Color.FromArgb(56, 189, 248);
        static readonly Color AccentBg = Color.FromArgb(22, 50, 68);
        static readonly Color Ok = Color.FromArgb(74, 222, 128);
        static readonly Color Warn = Color.FromArgb(251, 191, 36);
        static readonly Color Err = Color.FromArgb(248, 113, 113);
        static readonly Color InfoBar = Color.FromArgb(82, 87, 98);

        static readonly Regex RxLine = new Regex(@"^\[(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z)\]\s?(.*)$", RegexOptions.Compiled);

        sealed class LogEntry
        {
            public int Level;
            public int Cats;
            public DateTime? Time;
            public string TimeText;
            public string Message;
            public string Key;
            public string Folded;
            public override string ToString() { return Message ?? ""; }
        }

        sealed class BufferedListBox : ListBox
        {
            public BufferedListBox()
            {
                DoubleBuffered = true;
                ResizeRedraw = true;
            }
        }

        readonly string _logPath;
        readonly string _dataDir;
        readonly float _scale;
        readonly List<LogEntry> _lines = new List<LogEntry>();
        readonly Font _fTitle;
        readonly Font _fSub;
        readonly Font _fUi;
        readonly Font _fList;
        readonly Label _title;
        readonly Label _sub;
        readonly Button _bRefresh;
        readonly Button _bCopy;
        readonly Button _bDir;
        readonly FlowLayoutPanel _chips;
        readonly Button _bAll;
        readonly Button _bRot;
        readonly Button _bErr;
        readonly Button _bSys;
        readonly Panel _searchBox;
        readonly TextBox _search;
        readonly Label _searchHint;
        readonly CheckBox _live;
        readonly Panel _listHost;
        readonly BufferedListBox _list;
        readonly Label _lblEmpty;
        readonly Label _status;
        readonly Label _updated;
        readonly Label _detail;
        readonly ToolTip _tips;
        readonly Timer _timer;
        readonly Icon _appIcon;
        int _filterMode;
        long _lastLen = -1;
        DateTime _lastWriteUtc = DateTime.MinValue;
        bool _missing;
        readonly string _hintDetail;

        public LogForm() : this(Paths.LogFile, Paths.StateDir) { }

        public LogForm(string logPath, string dataDir)
        {
            _logPath = string.IsNullOrEmpty(logPath) ? Paths.LogFile : logPath;
            _dataDir = string.IsNullOrEmpty(dataDir) ? Paths.StateDir : dataDir;
            _scale = DetectScale();

            Text = "AutoWARP — Log";
            BackColor = Bg;
            ForeColor = TextMain;
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(960), S(600));
            MinimumSize = new Size(S(840), S(460));
            KeyPreview = true;
            DoubleBuffered = true;
            _appIcon = null;
            try
            {
                Icon ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ic != null) { _appIcon = ic; Icon = ic; }
            }
            catch { }

            _fTitle = new Font("Segoe UI", 14.5f, FontStyle.Bold);
            _fSub = new Font("Segoe UI", 9f, FontStyle.Regular);
            _fUi = new Font("Segoe UI", 9f, FontStyle.Regular);
            _fList = new Font("Segoe UI", 9.25f, FontStyle.Regular);
            _hintDetail = "Clique numa linha para ver o texto completo · Ctrl+C copia · F5 atualiza";

            _title = NewLabel("Log do AutoWARP", _fTitle, TextMain);
            _sub = NewLabel("AutoWARP " + Engine.Version + "  ·  trocas de IP, avisos e serviços", _fSub, TextDim);

            _bRefresh = MakeButton("Atualizar");
            _bRefresh.Click += delegate { LoadLog(true); };
            _bCopy = MakeButton("Copiar");
            _bCopy.Click += delegate { CopySelected(); };
            _bCopy.Enabled = false;
            _bDir = MakeButton("Abrir pasta");
            _bDir.Click += delegate { OpenDataDir(); };

            _chips = new FlowLayoutPanel();
            _chips.FlowDirection = FlowDirection.LeftToRight;
            _chips.WrapContents = false;
            _chips.AutoSize = true;
            _chips.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _chips.BackColor = Bg;
            _chips.Padding = new Padding(0);
            _chips.Margin = new Padding(0);
            _bAll = MakeChip("Tudo");
            _bAll.Click += delegate { SetFilter(0); };
            _bRot = MakeChip("Trocas de IP");
            _bRot.Click += delegate { SetFilter(1); };
            _bErr = MakeChip("Erros e avisos");
            _bErr.Click += delegate { SetFilter(2); };
            _bSys = MakeChip("Sistema");
            _bSys.Click += delegate { SetFilter(3); };
            _chips.Controls.Add(_bAll);
            _chips.Controls.Add(_bRot);
            _chips.Controls.Add(_bErr);
            _chips.Controls.Add(_bSys);

            _searchBox = new Panel();
            _searchBox.BackColor = Border;
            _search = new TextBox();
            _search.BorderStyle = BorderStyle.None;
            _search.BackColor = Surface;
            _search.ForeColor = TextMain;
            _search.Font = _fUi;
            _search.AutoSize = false;
            _search.TextChanged += delegate { UpdateSearchHint(); ApplyView(IsAtBottom(), IsAtBottom() ? null : TopKey(), SelectedKey()); };
            _search.Enter += delegate { UpdateSearchHint(); };
            _search.Leave += delegate { UpdateSearchHint(); };
            _searchBox.Controls.Add(_search);
            _searchHint = new Label();
            _searchHint.Text = "Buscar (ex.: falha, IP, limite)";
            _searchHint.AutoSize = false;
            _searchHint.BackColor = Surface;
            _searchHint.ForeColor = HintDim;
            _searchHint.Font = _fUi;
            _searchHint.TextAlign = ContentAlignment.MiddleLeft;
            _searchHint.Cursor = Cursors.IBeam;
            _searchHint.Click += delegate { _search.Focus(); };
            _searchBox.Controls.Add(_searchHint);
            _searchHint.BringToFront();

            _live = new CheckBox();
            _live.Text = "Ao vivo";
            _live.Checked = true;
            _live.AutoSize = true;
            _live.FlatStyle = FlatStyle.Flat;
            _live.BackColor = Bg;
            _live.ForeColor = TextDim;
            _live.Font = _fUi;
            _live.Cursor = Cursors.Hand;

            _listHost = new Panel();
            _listHost.BackColor = Border;
            _listHost.Padding = new Padding(1);
            _list = new BufferedListBox();
            _list.DrawMode = DrawMode.OwnerDrawFixed;
            _list.ItemHeight = S(27);
            _list.IntegralHeight = false;
            _list.BorderStyle = BorderStyle.None;
            _list.BackColor = Bg;
            _list.ForeColor = TextMain;
            _list.Font = _fList;
            _list.SelectionMode = SelectionMode.One;
            _list.Dock = DockStyle.Fill;
            _list.DrawItem += OnDrawItem;
            _list.SelectedIndexChanged += delegate { UpdateDetail(); };
            _list.HandleCreated += delegate
            {
                // barra de rolagem escura no Windows 10/11 (ignorado se o tema não existir)
                try { SetWindowTheme(_list.Handle, "DarkMode_Explorer", null); } catch { }
            };
            _lblEmpty = new Label();
            _lblEmpty.Dock = DockStyle.Fill;
            _lblEmpty.BackColor = Bg;
            _lblEmpty.ForeColor = TextDim;
            _lblEmpty.Font = _fUi;
            _lblEmpty.TextAlign = ContentAlignment.MiddleCenter;
            _lblEmpty.Visible = false;
            _listHost.Controls.Add(_list);
            _listHost.Controls.Add(_lblEmpty);
            _lblEmpty.BringToFront();

            _status = NewLabel("Nenhum evento ainda", _fUi, TextDim);
            _updated = NewLabel("", _fUi, HintDim);
            _detail = new Label();
            _detail.AutoSize = false;
            _detail.AutoEllipsis = true;
            _detail.BackColor = Bg;
            _detail.ForeColor = HintDim;
            _detail.Font = _fUi;
            _detail.TextAlign = ContentAlignment.MiddleLeft;
            _detail.Text = _hintDetail;

            _tips = new ToolTip();
            _tips.SetToolTip(_bRefresh, "Recarrega o log agora (F5)");
            _tips.SetToolTip(_bCopy, "Copia a linha selecionada (Ctrl+C)");
            _tips.SetToolTip(_bDir, "Abre a pasta de dados do AutoWARP");
            _tips.SetToolTip(_live, "Atualiza a lista sozinho quando o log muda");
            _tips.SetToolTip(_bAll, "Mostra todos os eventos");
            _tips.SetToolTip(_bRot, "Trocas de IP, limites e continuações");
            _tips.SetToolTip(_bErr, "Falhas e avisos");
            _tips.SetToolTip(_bSys, "Início, fim e serviços vigiados");

            Controls.Add(_title);
            Controls.Add(_sub);
            Controls.Add(_bRefresh);
            Controls.Add(_bCopy);
            Controls.Add(_bDir);
            Controls.Add(_chips);
            Controls.Add(_searchBox);
            Controls.Add(_live);
            Controls.Add(_listHost);
            Controls.Add(_status);
            Controls.Add(_updated);
            Controls.Add(_detail);

            _timer = new Timer();
            _timer.Interval = 1000;
            _timer.Tick += delegate
            {
                if (_live.Checked) LoadLog(false);
            };

            Resize += delegate { LayoutUi(); };
            Shown += delegate
            {
                LayoutUi();
                UpdateSearchHint();
                LoadLog(true);
                _list.Focus();
                UpdateSearchHint();
                _timer.Start();
            };
            UpdateChipStyles();
            LayoutUi();
        }

        int S(int px) { return (int)Math.Round(px * _scale); }

        static float DetectScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
            }
            catch { return 1f; }
        }

        Label NewLabel(string text, Font font, Color color)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = font;
            l.ForeColor = color;
            l.BackColor = Bg;
            l.AutoSize = true;
            l.Margin = new Padding(0);
            return l;
        }

        Button MakeButton(string text)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Border;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(44, 47, 55);
            b.FlatAppearance.MouseDownBackColor = Color.FromArgb(52, 56, 65);
            b.BackColor = Surface;
            b.ForeColor = TextMain;
            b.Font = _fUi;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.Padding = new Padding(S(8), S(4), S(8), S(4));
            b.Margin = new Padding(0);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            return b;
        }

        Button MakeChip(string text)
        {
            Button b = MakeButton(text);
            b.Padding = new Padding(S(10), S(3), S(10), S(3));
            b.Margin = new Padding(0, 0, S(6), 0);
            b.TabStop = false;
            return b;
        }

        void StyleChip(Button b, bool active)
        {
            b.BackColor = active ? AccentBg : Surface;
            b.ForeColor = active ? Color.FromArgb(224, 242, 254) : TextDim;
            b.FlatAppearance.BorderColor = active ? Accent : Border;
            b.FlatAppearance.MouseOverBackColor = active ? Color.FromArgb(27, 60, 82) : Color.FromArgb(44, 47, 55);
            b.FlatAppearance.MouseDownBackColor = active ? Color.FromArgb(30, 68, 92) : Color.FromArgb(52, 56, 65);
        }

        void UpdateChipStyles()
        {
            StyleChip(_bAll, _filterMode == 0);
            StyleChip(_bRot, _filterMode == 1);
            StyleChip(_bErr, _filterMode == 2);
            StyleChip(_bSys, _filterMode == 3);
        }

        void LayoutUi()
        {
            if (_title == null) return;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            int pad = S(20);

            _title.Location = new Point(pad, S(12));
            _sub.Location = new Point(pad + 1, S(42));

            int by = S(16);
            int gap = S(8);
            int right = w - pad;
            _bDir.Location = new Point(right - _bDir.PreferredSize.Width, by);
            _bCopy.Location = new Point(_bDir.Left - gap - _bCopy.PreferredSize.Width, by);
            _bRefresh.Location = new Point(_bCopy.Left - gap - _bRefresh.PreferredSize.Width, by);

            int rowY = S(76);
            int rowH = S(30);
            _chips.Location = new Point(pad, rowY);
            _chips.PerformLayout();
            int chipsW = _chips.Width;

            int liveH = _live.PreferredSize.Height;
            _live.Location = new Point(right - _live.PreferredSize.Width, rowY + Math.Max(0, (rowH - liveH) / 2));

            int sbRight = _live.Left - S(12);
            int sbLeftMin = pad + chipsW + S(16);
            int sbW = Math.Min(S(260), Math.Max(S(130), sbRight - sbLeftMin));
            _searchBox.SetBounds(sbRight - sbW, rowY, sbW, rowH);
            _search.SetBounds(S(8), Math.Max(2, (rowH - S(22)) / 2), Math.Max(S(60), sbW - S(16)), S(22));
            if (_searchHint != null)
                _searchHint.SetBounds(_search.Left + S(3), _search.Top, Math.Max(10, _search.Width - S(4)), _search.Height);

            int listTop = rowY + rowH + S(12);
            int footerTop = h - S(62);
            int listH = Math.Max(S(80), footerTop - S(10) - listTop);
            _listHost.SetBounds(pad, listTop, Math.Max(S(200), w - pad * 2), listH);

            _status.Location = new Point(pad, footerTop + S(8));
            _updated.Location = new Point(right - _updated.PreferredSize.Width, footerTop + S(8));
            _detail.SetBounds(pad, footerTop + S(32), Math.Max(S(100), w - pad * 2), S(20));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int pad = S(20);
            using (Pen p = new Pen(Border))
                e.Graphics.DrawLine(p, pad, ClientSize.Height - S(62), ClientSize.Width - pad, ClientSize.Height - S(62));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref on, 4) != 0)
                    DwmSetWindowAttribute(Handle, 19, ref on, 4);
            }
            catch { }
            try
            {
                int cap = RefColor(Bg);
                DwmSetWindowAttribute(Handle, 35, ref cap, 4);
                int txt = RefColor(TextMain);
                DwmSetWindowAttribute(Handle, 36, ref txt, 4);
                int bord = RefColor(Border);
                DwmSetWindowAttribute(Handle, 34, ref bord, 4);
            }
            catch { }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled) return;
            if (e.KeyCode == Keys.F5)
            {
                LoadLog(true);
                e.Handled = true;
            }
            else if (e.Control && e.KeyCode == Keys.C)
            {
                if (!_search.Focused) { CopySelected(); e.Handled = true; }
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                if (_search.Text.Length > 0) _search.Text = "";
                else Close();
            }
        }

        public void ReloadNow()
        {
            try { LoadLog(true); } catch { }
        }

        void UpdateSearchHint()
        {
            if (_searchHint == null) return;
            _searchHint.Visible = _search.Text.Length == 0 && !_search.Focused;
        }

        void OpenDataDir()
        {
            try
            {
                Directory.CreateDirectory(_dataDir);
                Process.Start("explorer.exe", "\"" + _dataDir + "\"");
            }
            catch { }
        }

        // ---- leitura e filtro ----

        void LoadLog(bool force)
        {
            try
            {
                FileInfo fi = new FileInfo(_logPath);
                if (!fi.Exists)
                {
                    if (_missing && !force) return;
                    _missing = true;
                    _lastLen = -1;
                    _lastWriteUtc = DateTime.MinValue;
                    _lines.Clear();
                    ApplyView(true, null, null);
                    return;
                }
                long len = fi.Length;
                DateTime mtime = fi.LastWriteTimeUtc;
                if (!force && !_missing && len == _lastLen && mtime == _lastWriteUtc) return;
                bool follow = force || _missing || IsAtBottom();
                string topKey = follow ? null : TopKey();
                string selKey = SelectedKey();
                string text;
                using (FileStream fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, new UTF8Encoding(false), true))
                    text = sr.ReadToEnd();
                _missing = false;
                _lastLen = len;
                _lastWriteUtc = mtime;
                ParseText(text);
                ApplyView(follow, topKey, selKey);
            }
            catch (IOException) { /* log em uso/rotação: tenta de novo no próximo ciclo */ }
            catch (Exception e)
            {
                _detail.ForeColor = Err;
                _detail.Text = "Não consegui ler o log: " + e.Message;
            }
        }

        void ParseText(string text)
        {
            _lines.Clear();
            string[] raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int end = raw.Length;
            while (end > 0 && raw[end - 1].Length == 0) end--;
            int start = Math.Max(0, end - MAX_LINES);
            DateTime today = DateTime.Today;
            for (int i = start; i < end; i++)
            {
                string line = raw[i];
                if (line.Length == 0) continue;
                LogEntry en = new LogEntry();
                en.Message = line;
                Match m = RxLine.Match(line);
                if (m.Success)
                {
                    DateTime utc;
                    if (DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
                    {
                        DateTime local = utc.ToLocalTime();
                        en.Time = local;
                        if (local.Date == today) en.TimeText = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                        else if (local.Year == today.Year) en.TimeText = local.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);
                        else en.TimeText = local.ToString("dd/MM/yy HH:mm", CultureInfo.InvariantCulture);
                    }
                    en.Message = m.Groups[2].Value;
                }
                if (en.TimeText == null) en.TimeText = "";
                Classify(en);
                en.Key = (en.Time.HasValue ? en.Time.Value.Ticks.ToString(CultureInfo.InvariantCulture) : "x") + "|" + en.Message;
                _lines.Add(en);
            }
        }

        static string Fold(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string n;
            try { n = s.Normalize(NormalizationForm.FormD); }
            catch { n = s; }
            StringBuilder sb = new StringBuilder(n.Length);
            for (int i = 0; i < n.Length; i++)
            {
                char c = n[i];
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        static bool HasAny(string haystack, params string[] needles)
        {
            for (int i = 0; i < needles.Length; i++)
                if (haystack.IndexOf(needles[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        static void Classify(LogEntry en)
        {
            string low = Fold(en.Message);
            // "AutoWARP" contém "warp"; tira o nome do app para não classificar início/fim como troca de IP.
            string cls = low.Replace("autowarp", " ");
            bool isAviso = low.StartsWith("aviso:");
            bool rot = HasAny(cls,
                "limite detectado", "limite voltou", "limite antigo", "troca de ip", "rotacion",
                "ip atual antes da troca", "ip novo", "usando o ip", "warp", "tunel", "modo proxy",
                "continuacao", "trava de espera", "mensagem nova depois do erro", "envio recusado",
                "envio falhou", "usuario continuou");
            bool ok = HasAny(cls, "reconectado com ip novo", "continuacao enviada");
            bool err = HasAny(cls,
                "falhou", "falha", "ilegivel", "invalida", "invalido", "recusado", "recusou", "exception",
                "timeout", "timed out", "nao consegui", "nao li ", "nao foi possivel", "nao gravei",
                "erro inesperado", "erro de interface", "erro nao tratado", "erro na descoberta",
                "erro na varredura");
            bool warn = isAviso || HasAny(cls, "aviso:", "sem resposta", "ignorado", "nao enviada");
            bool sys = HasAny(cls,
                "iniciado", "encerrado", "inicio com o windows", "notificacoes na tela",
                "desativado pelo icone", "servico vigiado", "servico saiu", "servico ", "state.json",
                "prefs.json", "config invalida", "padrao invalido", "descoberta de servicos",
                "varredura", "vigia", "erro de interface", "erro nao tratado", "logoff");

            int level = LVL_INFO;
            if (err && !isAviso) level = LVL_ERR;
            else if (warn) level = LVL_WARN;
            else if (ok) level = LVL_OK;
            else if (rot) level = LVL_ROT;

            int cats = 0;
            if (rot) cats |= CAT_ROT;
            if (level == LVL_ERR || level == LVL_WARN) cats |= CAT_ERR;
            if (sys) cats |= CAT_SYS;

            en.Level = level;
            en.Cats = cats;
            en.Folded = low + " " + (en.TimeText ?? "");
        }

        bool FilterOk(int cats)
        {
            switch (_filterMode)
            {
                case 1: return (cats & CAT_ROT) != 0;
                case 2: return (cats & CAT_ERR) != 0;
                case 3: return (cats & CAT_SYS) != 0;
                default: return true;
            }
        }

        void SetFilter(int mode)
        {
            if (_filterMode == mode) return;
            _filterMode = mode;
            UpdateChipStyles();
            ApplyView(true, null, SelectedKey());
        }

        void ApplyView(bool followBottom, string topKey, string selKey)
        {
            string[] terms = Fold(_search.Text ?? "").Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int shown = 0;
            int cRot = 0, cErr = 0, cSys = 0;
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                for (int i = 0; i < _lines.Count; i++)
                {
                    LogEntry e = _lines[i];
                    if ((e.Cats & CAT_ROT) != 0) cRot++;
                    if ((e.Cats & CAT_ERR) != 0) cErr++;
                    if ((e.Cats & CAT_SYS) != 0) cSys++;
                    if (!FilterOk(e.Cats)) continue;
                    bool ok = true;
                    for (int t = 0; t < terms.Length; t++)
                    {
                        if (e.Folded.IndexOf(terms[t], StringComparison.Ordinal) < 0) { ok = false; break; }
                    }
                    if (!ok) continue;
                    _list.Items.Add(e);
                    shown++;
                }
            }
            finally { _list.EndUpdate(); }

            _bAll.Text = "Tudo (" + _lines.Count + ")";
            _bRot.Text = "Trocas de IP (" + cRot + ")";
            _bErr.Text = "Erros e avisos (" + cErr + ")";
            _bSys.Text = "Sistema (" + cSys + ")";
            UpdateChipStyles();

            if (_lines.Count == 0)
            {
                _status.Text = "Nenhum evento ainda";
                _lblEmpty.Text = "Nenhum evento registrado ainda.\n\nO AutoWARP grava o log em:\n" + _logPath;
            }
            else
            {
                _status.Text = "Mostrando " + shown + " de " + _lines.Count + (_lines.Count == 1 ? " evento" : " eventos");
                _lblEmpty.Text = "Nenhum evento com esse filtro ou busca.\nTente outro termo ou clique em Tudo.";
            }
            _lblEmpty.Visible = _list.Items.Count == 0;
            if (_lblEmpty.Visible) _lblEmpty.BringToFront();
            _updated.Text = "Atualizado às " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            if (shown > 0)
            {
                if (followBottom) ScrollToBottom();
                else if (!string.IsNullOrEmpty(topKey))
                {
                    int ti = FindItem(topKey);
                    if (ti >= 0) _list.TopIndex = ti;
                }
                if (!string.IsNullOrEmpty(selKey))
                {
                    int si = FindItem(selKey);
                    if (si >= 0) _list.SelectedIndex = si;
                }
            }
            UpdateDetail();
            LayoutUi();
        }

        void ScrollToBottom()
        {
            if (_list.Items.Count == 0) return;
            int vis = Math.Max(1, _list.ClientSize.Height / Math.Max(1, _list.ItemHeight));
            int top = Math.Max(0, _list.Items.Count - vis);
            try { _list.TopIndex = top; } catch { }
        }

        bool IsAtBottom()
        {
            int n = _list.Items.Count;
            if (n == 0) return true;
            try
            {
                Rectangle last = _list.GetItemRectangle(n - 1);
                return last.Bottom <= _list.ClientSize.Height + 2 && last.Top >= 0;
            }
            catch { return true; }
        }

        string TopKey()
        {
            int i = _list.TopIndex;
            if (i < 0 || i >= _list.Items.Count) return null;
            LogEntry e = _list.Items[i] as LogEntry;
            return e != null ? e.Key : null;
        }

        string SelectedKey()
        {
            LogEntry e = _list.SelectedItem as LogEntry;
            return e != null ? e.Key : null;
        }

        int FindItem(string key)
        {
            for (int i = 0; i < _list.Items.Count; i++)
            {
                LogEntry e = _list.Items[i] as LogEntry;
                if (e != null && e.Key == key) return i;
            }
            return -1;
        }

        void CopySelected()
        {
            LogEntry en = _list.SelectedItem as LogEntry;
            if (en == null) return;
            string stamp = en.Time.HasValue ? en.Time.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " : "";
            try
            {
                Clipboard.SetText(stamp + en.Message);
                _detail.ForeColor = Ok;
                _detail.Text = "Linha copiada para a área de transferência.";
            }
            catch { }
        }

        void UpdateDetail()
        {
            LogEntry en = _list.SelectedItem as LogEntry;
            _bCopy.Enabled = en != null;
            if (en == null)
            {
                _detail.ForeColor = HintDim;
                _detail.Text = _hintDetail;
            }
            else
            {
                _detail.ForeColor = TextMain;
                _detail.Text = en.Time.HasValue
                    ? en.Time.Value.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) + "   " + en.Message
                    : en.Message;
            }
        }

        void OnDrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _list.Items.Count) return;
            Graphics g = e.Graphics;
            Rectangle r = new Rectangle(0, e.Bounds.Top, _list.ClientSize.Width, e.Bounds.Height);
            bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (SolidBrush bg = new SolidBrush(sel ? BgSel : Bg)) g.FillRectangle(bg, r);
            LogEntry en = _list.Items[e.Index] as LogEntry;
            if (en == null) return;

            int barX = S(4);
            int barW = S(3);
            int barPad = S(5);
            using (SolidBrush bar = new SolidBrush(BarColor(en.Level)))
                g.FillRectangle(bar, barX, r.Top + barPad, barW, Math.Max(1, r.Height - barPad * 2));

            int x0 = S(14);
            int timeW = S(94);
            int msgX = x0 + timeW;
            int msgW = Math.Max(10, r.Width - msgX - S(10));
            TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g, en.TimeText ?? "", _fList, new Rectangle(x0, r.Top, timeW, r.Height), TextDim, flags);
            TextRenderer.DrawText(g, en.Message ?? "", _fList, new Rectangle(msgX, r.Top, msgW, r.Height), TextColor(en.Level), flags);
        }

        static Color BarColor(int level)
        {
            switch (level)
            {
                case LVL_ROT: return Accent;
                case LVL_OK: return Ok;
                case LVL_WARN: return Warn;
                case LVL_ERR: return Err;
                default: return InfoBar;
            }
        }

        static Color TextColor(int level)
        {
            switch (level)
            {
                case LVL_ROT: return Color.FromArgb(125, 211, 252);
                case LVL_OK: return Color.FromArgb(134, 239, 172);
                case LVL_WARN: return Color.FromArgb(253, 230, 138);
                case LVL_ERR: return Color.FromArgb(252, 165, 165);
                default: return TextMain;
            }
        }

        static int RefColor(Color c) { return c.R | (c.G << 8) | (c.B << 16); }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { if (_timer != null) { _timer.Stop(); _timer.Dispose(); } } catch { }
            }
            base.Dispose(disposing);
            if (disposing)
            {
                try { if (_tips != null) _tips.Dispose(); } catch { }
                try { if (_fTitle != null) _fTitle.Dispose(); } catch { }
                try { if (_fSub != null) _fSub.Dispose(); } catch { }
                try { if (_fUi != null) _fUi.Dispose(); } catch { }
                try { if (_fList != null) _fList.Dispose(); } catch { }
                try { if (_appIcon != null) _appIcon.Dispose(); } catch { }
            }
        }
    }
}
