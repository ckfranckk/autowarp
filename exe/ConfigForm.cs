// Painel de configuração do AutoWARP — janela WinForms leve (sem dependências externas).
// Abre pelo menu "Configurações…"; grava strategy/proxies/tentativas/retorno no config.json
// (mesma pasta do log). O motor recarrega a config sozinho (hot-reload por mtime).
// Código em subconjunto C# 5 para compilar também com o csc.exe do Windows.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AutoWarp
{
    internal sealed class ConfigForm : Form
    {
        static readonly Color Bg = Color.FromArgb(24, 25, 29);
        static readonly Color Surface = Color.FromArgb(30, 31, 36);
        static readonly Color Border = Color.FromArgb(58, 60, 67);
        static readonly Color Fg = Color.FromArgb(233, 234, 238);
        static readonly Color FgDim = Color.FromArgb(160, 163, 171);
        static readonly Color Accent = Color.FromArgb(56, 189, 248);

        readonly JavaScriptSerializer _js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly ComboBox _cbStrategy;
        readonly TextBox _txtProxies;
        readonly NumericUpDown _numAttempts;
        readonly NumericUpDown _numReturn;
        // v4: cascata WARP → clean endpoint → Tor → proxy + verificador de atualização
        readonly CheckBox _cbClean;
        readonly TextBox _txtEndpoints;
        readonly NumericUpDown _numCleanAttempts;
        readonly CheckBox _cbTor;
        readonly NumericUpDown _numTorAttempts;
        readonly NumericUpDown _numBurnedTtl;
        readonly CheckBox _cbUpdate;
        readonly NumericUpDown _numUpdateHours;
        readonly Label _lblError;
        readonly Button _btnSave;
        readonly Button _btnCancel;
        readonly AppConfig _current;

        public ConfigForm(AppConfig cfg)
        {
            _current = cfg;
            Text = "Configurações do AutoWARP";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg;
            ForeColor = Fg;
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(560, 730);

            int y = 16;
            Label title = MakeLabel("Como o AutoWARP resolve o limite", Fg, true);
            title.SetBounds(16, y, 520, 20); y += 24;
            Label sub = MakeLabel("A cota gratuita é cobrada por IP de saída. Os IPs do WARP são divididos com outros usuários; um proxy próprio muda a saída do CLI.", FgDim, false);
            sub.SetBounds(16, y, 528, 30); y += 38;

            Label l1 = MakeLabel("Estratégia", Fg, true);
            l1.SetBounds(16, y, 300, 18); y += 20;
            _cbStrategy = new ComboBox();
            _cbStrategy.DropDownStyle = ComboBoxStyle.DropDownList;
            _cbStrategy.Items.Add("Só WARP (comportamento antigo)");
            _cbStrategy.Items.Add("WARP primeiro; proxy depois de N tentativas sem progresso");
            _cbStrategy.Items.Add("Só proxy (usa o proxy desde o primeiro limite)");
            if (cfg.strategy == "warp") _cbStrategy.SelectedIndex = 0;
            else if (cfg.strategy == "proxy") _cbStrategy.SelectedIndex = 2;
            else _cbStrategy.SelectedIndex = 1;
            StyleCombo(_cbStrategy);
            _cbStrategy.SetBounds(16, y, 528, 24); y += 34;

            Label l2 = MakeLabel("Proxies (um por linha) — http:// ou https://, com usuário:senha@ se precisar", Fg, true);
            l2.SetBounds(16, y, 520, 18); y += 20;
            _txtProxies = new TextBox();
            _txtProxies.Multiline = true;
            _txtProxies.ScrollBars = ScrollBars.Vertical;
            _txtProxies.AcceptsReturn = true;
            _txtProxies.WordWrap = false;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < cfg.proxies.Length; i++)
            {
                if (i > 0) sb.Append("\r\n");
                sb.Append(cfg.proxies[i]);
            }
            _txtProxies.Text = sb.ToString();
            StyleInput(_txtProxies);
            _txtProxies.SetBounds(16, y, 528, 92); y += 100;

            Label l3 = MakeLabel("Tentativas no WARP antes de passar ao proxy", Fg, true);
            l3.SetBounds(16, y, 340, 18);
            _numAttempts = new NumericUpDown();
            _numAttempts.Minimum = 1; _numAttempts.Maximum = 100;
            _numAttempts.Value = Clamp(cfg.warpAttemptsBeforeProxy, 1, 100);
            StyleNum(_numAttempts);
            _numAttempts.SetBounds(400, y - 2, 144, 24);
            y += 32;

            Label l4 = MakeLabel("Voltar ao WARP após (minutos sem nenhum limite)", Fg, true);
            l4.SetBounds(16, y, 340, 18);
            _numReturn = new NumericUpDown();
            _numReturn.Minimum = 1; _numReturn.Maximum = 1440;
            _numReturn.Value = Clamp(cfg.proxyReturnMinutes, 1, 1440);
            StyleNum(_numReturn);
            _numReturn.SetBounds(400, y - 2, 144, 24);
            y += 40;

            // ---------- v4: cascata de saída ----------
            Label l5 = MakeLabel("Cascata de saída após o WARP (só usada se a estratégia não for Só WARP / Só proxy)", Fg, true);
            l5.SetBounds(16, y, 528, 18); y += 22;

            _cbClean = new CheckBox();
            _cbClean.Text = "Usar clean endpoint do WARP (troca o endpoint do túnel)";
            _cbClean.Checked = cfg.cleanEnabled;
            _cbClean.ForeColor = Fg;
            _cbClean.BackColor = Bg;
            _cbClean.SetBounds(16, y, 528, 20); y += 24;

            Label l6 = MakeLabel("Endpoints clean (um por linha; IP ou IP:porta; vazio = lista padrão)", Fg, true);
            l6.SetBounds(16, y, 520, 18); y += 20;
            _txtEndpoints = new TextBox();
            _txtEndpoints.Multiline = true;
            _txtEndpoints.ScrollBars = ScrollBars.Vertical;
            _txtEndpoints.AcceptsReturn = true;
            _txtEndpoints.WordWrap = false;
            StringBuilder se = new StringBuilder();
            for (int i = 0; i < cfg.cleanEndpoints.Length; i++)
            {
                if (i > 0) se.Append("\r\n");
                se.Append(cfg.cleanEndpoints[i]);
            }
            _txtEndpoints.Text = se.ToString();
            StyleInput(_txtEndpoints);
            _txtEndpoints.SetBounds(16, y, 528, 56); y += 64;

            Label l7 = MakeLabel("Tentativas no clean endpoint antes do Tor", Fg, true);
            l7.SetBounds(16, y, 340, 18);
            _numCleanAttempts = new NumericUpDown();
            _numCleanAttempts.Minimum = 1; _numCleanAttempts.Maximum = 100;
            _numCleanAttempts.Value = Clamp(cfg.cleanAttemptsBeforeNext, 1, 100);
            StyleNum(_numCleanAttempts);
            _numCleanAttempts.SetBounds(400, y - 2, 144, 24);
            y += 32;

            _cbTor = new CheckBox();
            _cbTor.Text = "Usar Tor como próxima etapa (baixa o Tor portátil na 1ª vez)";
            _cbTor.Checked = cfg.torEnabled;
            _cbTor.ForeColor = Fg;
            _cbTor.BackColor = Bg;
            _cbTor.SetBounds(16, y, 528, 20); y += 24;

            Label l8 = MakeLabel("Tentativas no Tor antes do proxy", Fg, true);
            l8.SetBounds(16, y, 340, 18);
            _numTorAttempts = new NumericUpDown();
            _numTorAttempts.Minimum = 1; _numTorAttempts.Maximum = 100;
            _numTorAttempts.Value = Clamp(cfg.torAttemptsBeforeNext, 1, 100);
            StyleNum(_numTorAttempts);
            _numTorAttempts.SetBounds(400, y - 2, 144, 24);
            y += 32;

            Label l9 = MakeLabel("IP queimado expira em (minutos; 0 = próximo 00:00 UTC)", Fg, true);
            l9.SetBounds(16, y, 340, 18);
            _numBurnedTtl = new NumericUpDown();
            _numBurnedTtl.Minimum = 0; _numBurnedTtl.Maximum = 4320;
            _numBurnedTtl.Value = Clamp(cfg.burnedTtlMinutes, 0, 4320);
            StyleNum(_numBurnedTtl);
            _numBurnedTtl.SetBounds(400, y - 2, 144, 24);
            y += 32;

            _cbUpdate = new CheckBox();
            _cbUpdate.Text = "Verificar atualizações (só avisa; nunca atualiza sozinho)";
            _cbUpdate.Checked = cfg.updateCheckEnabled;
            _cbUpdate.ForeColor = Fg;
            _cbUpdate.BackColor = Bg;
            _cbUpdate.SetBounds(16, y, 528, 20); y += 24;

            Label l10 = MakeLabel("Verificar atualizações a cada (horas)", Fg, true);
            l10.SetBounds(16, y, 340, 18);
            _numUpdateHours = new NumericUpDown();
            _numUpdateHours.Minimum = 1; _numUpdateHours.Maximum = 168;
            _numUpdateHours.Value = Clamp(cfg.updateCheckIntervalHours, 1, 168);
            StyleNum(_numUpdateHours);
            _numUpdateHours.SetBounds(400, y - 2, 144, 24);
            y += 34;

            _lblError = MakeLabel("", Color.FromArgb(248, 113, 113), false);
            _lblError.SetBounds(16, y, 528, 18); y += 24;

            _btnSave = new Button();
            _btnSave.Text = "Salvar";
            _btnSave.BackColor = Accent;
            _btnSave.ForeColor = Color.FromArgb(12, 16, 22);
            _btnSave.FlatStyle = FlatStyle.Flat;
            _btnSave.FlatAppearance.BorderSize = 0;
            _btnSave.SetBounds(336, y, 100, 30);
            _btnSave.Click += delegate { Save(); };

            _btnCancel = new Button();
            _btnCancel.Text = "Cancelar";
            _btnCancel.BackColor = Surface;
            _btnCancel.ForeColor = Fg;
            _btnCancel.FlatStyle = FlatStyle.Flat;
            _btnCancel.FlatAppearance.BorderColor = Border;
            _btnCancel.SetBounds(444, y, 100, 30);
            _btnCancel.Click += delegate { Close(); };
            Controls.Add(_btnSave);
            Controls.Add(_btnCancel);

            Controls.Add(title);
            Controls.Add(sub);
            Controls.Add(l1);
            Controls.Add(_cbStrategy);
            Controls.Add(l2);
            Controls.Add(_txtProxies);
            Controls.Add(l3);
            Controls.Add(_numAttempts);
            Controls.Add(l4);
            Controls.Add(_numReturn);
            Controls.Add(l5);
            Controls.Add(_cbClean);
            Controls.Add(l6);
            Controls.Add(_txtEndpoints);
            Controls.Add(l7);
            Controls.Add(_numCleanAttempts);
            Controls.Add(_cbTor);
            Controls.Add(l8);
            Controls.Add(_numTorAttempts);
            Controls.Add(l9);
            Controls.Add(_numBurnedTtl);
            Controls.Add(_cbUpdate);
            Controls.Add(l10);
            Controls.Add(_numUpdateHours);
            Controls.Add(_lblError);
            AcceptButton = _btnSave;
            CancelButton = _btnCancel;
        }

        static decimal Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        Label MakeLabel(string text, Color color, bool bold)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = color;
            l.BackColor = Bg;
            l.AutoSize = false;
            try { if (bold) l.Font = new Font(l.Font, FontStyle.Bold); } catch { }
            return l;
        }

        void StyleCombo(ComboBox c)
        {
            c.BackColor = Surface;
            c.ForeColor = Fg;
            c.FlatStyle = FlatStyle.Flat;
        }

        void StyleInput(TextBox t)
        {
            t.BackColor = Surface;
            t.ForeColor = Fg;
            t.BorderStyle = BorderStyle.FixedSingle;
        }

        void StyleNum(NumericUpDown n)
        {
            n.BackColor = Surface;
            n.ForeColor = Fg;
            n.BorderStyle = BorderStyle.FixedSingle;
        }

        // Grava no config.json preservando as outras chaves; o motor recarrega sozinho.
        void Save()
        {
            try
            {
                string strategy = _cbStrategy.SelectedIndex == 0 ? "warp" : (_cbStrategy.SelectedIndex == 2 ? "proxy" : "warp-then-proxy");
                List<string> proxies = new List<string>();
                foreach (string raw in _txtProxies.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string s = raw.Trim().TrimEnd('/');
                    if (s.Length == 0) continue;
                    if (s.ToLowerInvariant().StartsWith("socks"))
                    {
                        _lblError.Text = "socks não é verificado nesta versão; use um proxy http:// ou https://.";
                        return;
                    }
                    Uri u;
                    if (!Uri.TryCreate(s, UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) || u.Host.Length == 0)
                    {
                        _lblError.Text = "URL de proxy inválida: " + s;
                        return;
                    }
                    proxies.Add(s);
                }
                if (strategy == "proxy" && proxies.Count == 0)
                {
                    _lblError.Text = "Só-proxy precisa de pelo menos um proxy na lista.";
                    return;
                }
                List<string> endpoints = new List<string>();
                foreach (string rawEp in _txtEndpoints.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string ep = rawEp.Trim();
                    if (ep.Length == 0) continue;
                    string hostPart = ep;
                    int colon = hostPart.LastIndexOf(':');
                    if (colon >= 0) hostPart = hostPart.Substring(0, colon);
                    IPAddress parsedIp;
                    if (!IPAddress.TryParse(hostPart, out parsedIp))
                    {
                        _lblError.Text = "Endpoint clean inválido: " + rawEp;
                        return;
                    }
                    if (ep.IndexOf(':') < 0) ep = ep + ":2408";
                    endpoints.Add(ep);
                }

                Dictionary<string, object> raw_cfg = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    object parsed = _js.DeserializeObject(File.ReadAllText(Paths.ConfigFile, Encoding.UTF8));
                    Dictionary<string, object> d = parsed as Dictionary<string, object>;
                    if (d != null) foreach (KeyValuePair<string, object> kv in d) raw_cfg[kv.Key] = kv.Value;
                }
                catch { }
                raw_cfg["strategy"] = strategy;
                raw_cfg["proxies"] = proxies.ToArray();
                raw_cfg["warpAttemptsBeforeProxy"] = (int)_numAttempts.Value;
                raw_cfg["warpAttemptsBeforeNext"] = (int)_numAttempts.Value;
                raw_cfg["proxyReturnMinutes"] = (int)_numReturn.Value;
                raw_cfg["cleanEnabled"] = _cbClean.Checked;
                raw_cfg["cleanEndpoints"] = endpoints.ToArray();
                raw_cfg["cleanAttemptsBeforeNext"] = (int)_numCleanAttempts.Value;
                raw_cfg["torEnabled"] = _cbTor.Checked;
                raw_cfg["torAttemptsBeforeNext"] = (int)_numTorAttempts.Value;
                raw_cfg["burnedTtlMinutes"] = (int)_numBurnedTtl.Value;
                raw_cfg["updateCheckEnabled"] = _cbUpdate.Checked;
                raw_cfg["updateCheckIntervalHours"] = (int)_numUpdateHours.Value;
                try { Directory.CreateDirectory(Path.GetDirectoryName(Paths.ConfigFile)); } catch { }
                File.WriteAllText(Paths.ConfigFile, _js.Serialize(raw_cfg), Paths.Utf8NoBom);
                Logger.Write("config salva pelo painel (strategy=" + strategy + ", proxies=" + proxies.Count + ", clean=" + _cbClean.Checked + ", tor=" + _cbTor.Checked + ")");
                if (Environment.GetEnvironmentVariable("AUTOWARP_NO_BALLOON") != "1")
                {
                    MessageBox.Show(this, "Configuração salva. O AutoWARP recarrega a config sozinho em poucos segundos.", "AutoWARP", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                Close();
            }
            catch (Exception e)
            {
                _lblError.Text = "Não consegui salvar: " + e.Message;
            }
        }
    }
}
