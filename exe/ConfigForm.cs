// Painel de configuração do AutoWARP — janela WinForms leve (sem dependências externas).
// Abre pelo menu "Configurações…"; grava strategy/proxies/cascata no config.json
// (mesma pasta do log). O motor recarrega a config sozinho (hot-reload por mtime).
// v4.1: linguagem simples, cartões por assunto, só o essencial na tela e um botão
// "Mostrar ajustes avançados" para o resto (progressive disclosure) + Restaurar padrão.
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
        static readonly Color FgDim = Color.FromArgb(150, 154, 162);
        static readonly Color Accent = Color.FromArgb(56, 189, 248);
        static readonly Color Warn = Color.FromArgb(248, 113, 113);

        const int W = 600;                     // largura do formulário
        const int Pad = 16;                    // margem externa
        const int CardW = W - Pad * 2;         // largura dos cartões (568)
        const int Card1Y = 104;
        const int Card1H = 100;
        const int Card2Y = Card1Y + Card1H + 8;   // 212
        const int Card2H = 208;
        const int ToggleY = Card2Y + Card2H + 10; // 430
        const int AdvY = ToggleY + 30;            // 460
        const int AdvH = 336;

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
        readonly CheckBox _chkAdv;
        readonly Panel _advPanel;
        readonly Label _lblStrategyHint;
        readonly Label _lblStatus;
        readonly Label _lblError;
        readonly Button _btnReset;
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

            // ---------- cabeçalho ----------
            Label title = MakeLabel("Configurações do AutoWARP", Fg, true, 12f);
            title.SetBounds(Pad, 12, CardW, 24);
            Label sub = MakeLabel("O padrão já funciona — não precisa mexer em nada. Mexa aqui só se quiser escolher o que acontece quando o limite diário bate.", FgDim, false, 8.25f);
            sub.SetBounds(Pad, 40, CardW, 30);
            _lblStatus = MakeLabel(StatusText(), FgDim, false, 8.25f);
            _lblStatus.SetBounds(Pad, 78, CardW, 16);

            // ---------- cartão 1: escolha principal ----------
            Panel card1 = MakeCard(Card1Y, Card1H, "1. Quando o limite diário bater");
            _cbStrategy = new ComboBox();
            _cbStrategy.DropDownStyle = ComboBoxStyle.DropDownList;
            _cbStrategy.Items.Add("Trocar o IP automaticamente (recomendado)");
            _cbStrategy.Items.Add("Só trocar pelo WARP");
            _cbStrategy.Items.Add("Usar apenas o meu proxy");
            if (cfg.strategy == "warp") _cbStrategy.SelectedIndex = 1;
            else if (cfg.strategy == "proxy") _cbStrategy.SelectedIndex = 2;
            else _cbStrategy.SelectedIndex = 0;
            StyleCombo(_cbStrategy);
            _cbStrategy.SetBounds(12, 36, CardW - 24, 26);
            _lblStrategyHint = MakeLabel("", FgDim, false, 8.25f);
            _lblStrategyHint.SetBounds(12, 66, CardW - 24, 30);
            card1.Controls.Add(_cbStrategy);
            card1.Controls.Add(_lblStrategyHint);

            // ---------- cartão 2: saídas alternativas ----------
            Panel card2 = MakeCard(Card2Y, Card2H, "2. Se o WARP não resolver, tente também");

            _cbClean = new CheckBox();
            _cbClean.Text = "Outros servidores do WARP (recomendado)";
            _cbClean.Checked = cfg.cleanEnabled;
            StyleCheck(_cbClean);
            _cbClean.SetBounds(12, 34, CardW - 24, 22);
            Label hClean = MakeLabel("Gira por outros servidores da Cloudflare para conseguir um IP diferente.", FgDim, false, 8.25f);
            hClean.SetBounds(32, 55, CardW - 48, 16);

            _cbTor = new CheckBox();
            _cbTor.Text = "Tor (última alternativa se você não usa proxy)";
            _cbTor.Checked = cfg.torEnabled;
            StyleCheck(_cbTor);
            _cbTor.SetBounds(12, 76, CardW - 24, 22);
            Label hTor = MakeLabel("Baixa o Tor portátil na primeira vez (~15 MB); não instala nada no PC.", FgDim, false, 8.25f);
            hTor.SetBounds(32, 97, CardW - 48, 16);

            Label lProxy = MakeLabel("Meus proxies (opcional)", Fg, true, 8.25f);
            lProxy.SetBounds(12, 117, CardW - 24, 16);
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
            _txtProxies.SetBounds(12, 135, CardW - 24, 46);
            Label hProxy = MakeLabel("Um por linha, ex.: http://usuario:senha@servidor:porta — deixe vazio se não tem.", FgDim, false, 8.25f);
            hProxy.SetBounds(12, 184, CardW - 24, 16);

            card2.Controls.Add(_cbClean);
            card2.Controls.Add(hClean);
            card2.Controls.Add(_cbTor);
            card2.Controls.Add(hTor);
            card2.Controls.Add(lProxy);
            card2.Controls.Add(_txtProxies);
            card2.Controls.Add(hProxy);

            // ---------- alternador dos ajustes avançados ----------
            _chkAdv = new CheckBox();
            _chkAdv.Text = "Mostrar ajustes avançados (tentativas, servidores, atualização)";
            _chkAdv.BackColor = Color.Transparent;
            _chkAdv.ForeColor = Accent;
            _chkAdv.Font = new Font("Segoe UI", 8.25f);
            _chkAdv.SetBounds(Pad, ToggleY, CardW, 22);

            // ---------- painel avançado ----------
            _advPanel = new Panel();
            _advPanel.BackColor = Surface;
            _advPanel.SetBounds(Pad, AdvY, CardW, AdvH);
            _advPanel.Visible = false;

            Label advTitle = MakeLabel("Ajustes avançados", Fg, true, 9f);
            advTitle.SetBounds(12, 12, CardW - 24, 18);
            Label advHint = MakeLabel("Quantas tentativas antes de passar para a próxima saída e outros números.", FgDim, false, 8.25f);
            advHint.SetBounds(12, 31, CardW - 24, 16);
            _advPanel.Controls.Add(advTitle);
            _advPanel.Controls.Add(advHint);

            _numAttempts = MakeNum(1, 100, Clamp(cfg.warpAttemptsBeforeProxy, 1, 100));
            Row(_advPanel, MakeLabel("Tentativas no WARP antes de trocar de saída", Fg, false, 8.25f), _numAttempts, 54);
            _numReturn = MakeNum(1, 1440, Clamp(cfg.proxyReturnMinutes, 1, 1440));
            Row(_advPanel, MakeLabel("Voltar a usar o WARP depois de (minutos sem limite)", Fg, false, 8.25f), _numReturn, 82);
            _numCleanAttempts = MakeNum(1, 100, Clamp(cfg.cleanAttemptsBeforeNext, 1, 100));
            Row(_advPanel, MakeLabel("Tentativas nos outros servidores antes do Tor", Fg, false, 8.25f), _numCleanAttempts, 110);
            _numTorAttempts = MakeNum(1, 100, Clamp(cfg.torAttemptsBeforeNext, 1, 100));
            Row(_advPanel, MakeLabel("Tentativas no Tor antes do proxy", Fg, false, 8.25f), _numTorAttempts, 138);
            _numBurnedTtl = MakeNum(0, 4320, Clamp(cfg.burnedTtlMinutes, 0, 4320));
            Row(_advPanel, MakeLabel("Esquecer IP com limite após (min.; 0 = meia-noite)", Fg, false, 8.25f), _numBurnedTtl, 166);

            Label lEndpoints = MakeLabel("Servidores do WARP (opcional — um por linha; IP ou IP:porta; vazio = lista padrão)", Fg, false, 8.25f);
            lEndpoints.SetBounds(12, 198, CardW - 24, 16);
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
            _txtEndpoints.SetBounds(12, 217, CardW - 24, 44);
            _advPanel.Controls.Add(lEndpoints);
            _advPanel.Controls.Add(_txtEndpoints);

            _cbUpdate = new CheckBox();
            _cbUpdate.Text = "Avisar no log quando sair versão nova (nunca atualiza sozinho)";
            _cbUpdate.Checked = cfg.updateCheckEnabled;
            StyleCheck(_cbUpdate);
            _cbUpdate.SetBounds(12, 269, CardW - 24, 22);
            _advPanel.Controls.Add(_cbUpdate);

            _numUpdateHours = MakeNum(1, 168, Clamp(cfg.updateCheckIntervalHours, 1, 168));
            Row(_advPanel, MakeLabel("Verificar a cada (horas)", Fg, false, 8.25f), _numUpdateHours, 299);

            // ---------- rodapé ----------
            _lblError = MakeLabel("", Warn, false, 8.25f);
            _lblError.SetBounds(Pad, AdvY, CardW, 20);

            _btnReset = new Button();
            _btnReset.Text = "Restaurar padrão";
            _btnReset.BackColor = Surface;
            _btnReset.ForeColor = FgDim;
            _btnReset.FlatStyle = FlatStyle.Flat;
            _btnReset.FlatAppearance.BorderColor = Border;
            _btnReset.SetBounds(Pad, AdvY + 26, 150, 30);
            _btnReset.Click += delegate { ResetToDefaults(); };

            _btnSave = new Button();
            _btnSave.Text = "Salvar";
            _btnSave.BackColor = Accent;
            _btnSave.ForeColor = Color.FromArgb(12, 16, 22);
            _btnSave.FlatStyle = FlatStyle.Flat;
            _btnSave.FlatAppearance.BorderSize = 0;
            _btnSave.SetBounds(W - Pad - 208, AdvY + 26, 100, 30);
            _btnSave.Click += delegate { Save(); };

            _btnCancel = new Button();
            _btnCancel.Text = "Cancelar";
            _btnCancel.BackColor = Surface;
            _btnCancel.ForeColor = Fg;
            _btnCancel.FlatStyle = FlatStyle.Flat;
            _btnCancel.FlatAppearance.BorderColor = Border;
            _btnCancel.SetBounds(W - Pad - 100, AdvY + 26, 100, 30);
            _btnCancel.Click += delegate { Close(); };

            Controls.Add(title);
            Controls.Add(sub);
            Controls.Add(_lblStatus);
            Controls.Add(card1);
            Controls.Add(card2);
            Controls.Add(_chkAdv);
            Controls.Add(_advPanel);
            Controls.Add(_lblError);
            Controls.Add(_btnReset);
            Controls.Add(_btnSave);
            Controls.Add(_btnCancel);

            _cbStrategy.SelectedIndexChanged += delegate { StrategyChanged(); };
            _chkAdv.CheckedChanged += delegate { ApplyAdvanced(_chkAdv.Checked); };

            AcceptButton = _btnSave;
            CancelButton = _btnCancel;
            StrategyChanged();
            ApplyAdvanced(false);
        }

        static decimal Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        // ---------- construção de controles ----------
        Label MakeLabel(string text, Color color, bool bold, float size)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = color;
            l.BackColor = Color.Transparent;
            l.AutoSize = false;
            l.Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            return l;
        }

        Panel MakeCard(int y, int h, string titleText)
        {
            Panel p = new Panel();
            p.BackColor = Surface;
            p.SetBounds(Pad, y, CardW, h);
            Label t = MakeLabel(titleText, Fg, true, 9f);
            t.SetBounds(12, 10, CardW - 24, 18);
            p.Controls.Add(t);
            return p;
        }

        NumericUpDown MakeNum(int min, int max, decimal value)
        {
            NumericUpDown n = new NumericUpDown();
            n.Minimum = min;
            n.Maximum = max;
            n.Value = value;
            n.BackColor = Surface;
            n.ForeColor = Fg;
            n.BorderStyle = BorderStyle.FixedSingle;
            return n;
        }

        static void Row(Panel p, Label label, Control num, int y)
        {
            label.SetBounds(12, y + 3, CardW - 24 - 144 - 16, 18);
            num.SetBounds(CardW - 12 - 144, y, 144, 24);
            p.Controls.Add(label);
            p.Controls.Add(num);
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

        void StyleCheck(CheckBox c)
        {
            c.BackColor = Color.Transparent;
            c.ForeColor = Fg;
        }

        // ---------- comportamento ----------
        void StrategyChanged()
        {
            int i = _cbStrategy.SelectedIndex;
            if (i == 1)
                _lblStrategyHint.Text = "Só troca o IP pelo WARP. Não usa outros servidores, Tor nem proxy.";
            else if (i == 2)
                _lblStrategyHint.Text = "Usa o proxy da lista abaixo desde o primeiro limite. Precisa ter pelo menos um proxy preenchido.";
            else
                _lblStrategyHint.Text = "Troca o IP pelo WARP e, se não melhorar, tenta outros servidores do WARP e depois o Tor. O proxy (se você tiver) entra por último.";
            _lblError.Text = "";
        }

        void ApplyAdvanced(bool on)
        {
            _advPanel.Visible = on;
            int fy = on ? AdvY + AdvH + 6 : AdvY;
            _lblError.SetBounds(Pad, fy, CardW, 20);
            _btnReset.SetBounds(Pad, fy + 26, 150, 30);
            _btnSave.SetBounds(W - Pad - 208, fy + 26, 100, 30);
            _btnCancel.SetBounds(W - Pad - 100, fy + 26, 100, 30);
            ClientSize = new Size(W, fy + 26 + 30 + 14);
            if (IsHandleCreated)
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
                if (Top < wa.Top) Top = wa.Top;
            }
        }

        void ResetToDefaults()
        {
            _cbStrategy.SelectedIndex = 0;
            _txtProxies.Text = "";
            _numAttempts.Value = 5;
            _numReturn.Value = 60;
            _cbClean.Checked = true;
            _txtEndpoints.Text = "";
            _numCleanAttempts.Value = 2;
            _cbTor.Checked = true;
            _numTorAttempts.Value = 2;
            _numBurnedTtl.Value = 0;
            _cbUpdate.Checked = true;
            _numUpdateHours.Value = 24;
            _lblError.Text = "";
        }

        // Linha de situação no topo, lida do state.json (opcional).
        string StatusText()
        {
            try
            {
                if (!File.Exists(Paths.StateFile)) return "Ainda sem registro de uso — o AutoWARP começa a trabalhar quando o limite bater.";
                Dictionary<string, object> st = _js.DeserializeObject(File.ReadAllText(Paths.StateFile, Encoding.UTF8)) as Dictionary<string, object>;
                if (st == null) return "";
                Dictionary<string, object> ex = st.ContainsKey("exit") ? st["exit"] as Dictionary<string, object> : null;
                string leg = ex != null && ex.ContainsKey("leg") && ex["leg"] != null ? Convert.ToString(ex["leg"]) : "warp";
                string ip = ex != null && ex.ContainsKey("lastEgressIp") && ex["lastEgressIp"] != null ? Convert.ToString(ex["lastEgressIp"]) : "";
                string label;
                if (leg == "clean") label = "outros servidores do WARP";
                else if (leg == "tor") label = "Tor";
                else if (leg == "proxy") label = "proxy";
                else label = "WARP";
                if (ip.Length == 0) return "Situação agora: usando " + label + ".";
                return "Situação agora: saindo por " + label + " · IP " + ip + ".";
            }
            catch { return ""; }
        }

        // Grava no config.json preservando as outras chaves; o motor recarrega sozinho.
        void Save()
        {
            try
            {
                _lblError.Text = "";
                string strategy = _cbStrategy.SelectedIndex == 1 ? "warp" : (_cbStrategy.SelectedIndex == 2 ? "proxy" : "warp-then-proxy");
                List<string> proxies = new List<string>();
                foreach (string raw in _txtProxies.Text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string s = raw.Trim().TrimEnd('/');
                    if (s.Length == 0) continue;
                    if (s.ToLowerInvariant().StartsWith("socks"))
                    {
                        _lblError.Text = "Esse tipo de proxy (socks) ainda não é aceito. Use um endereço http:// ou https://.";
                        return;
                    }
                    Uri u;
                    if (!Uri.TryCreate(s, UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) || u.Host.Length == 0)
                    {
                        _lblError.Text = "Proxy inválido: " + s + " — o formato é http://usuario:senha@servidor:porta";
                        return;
                    }
                    proxies.Add(s);
                }
                if (strategy == "proxy" && proxies.Count == 0)
                {
                    _lblError.Text = "Para usar só o proxy, preencha pelo menos um proxy na lista.";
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
                        _lblError.Text = "Servidor do WARP inválido: " + rawEp + " — use um IP, ex.: 162.159.192.1";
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
                    MessageBox.Show(this, "Configuração salva. O AutoWARP passa a usar isso sozinho em poucos segundos.", "AutoWARP", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
