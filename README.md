# AutoWARP

Troca o IP do Cloudflare WARP e reenvia a continuação quando qualquer CLI da família OpenCode (OpenCode, SpikerCode, Archive Code, LarpCode e forks) bate no limite de uso gratuito. Funciona para todas ao mesmo tempo: vigia os serviços locais de cada uma pelo mesmo HTTP delas próprias (`/api/info`, `/api/session`), então a sessão continuada é a mesma que está aberta no terminal.

Só usa a biblioteca padrão do Node. Nada é enviado para fora da máquina tirando as chamadas que o próprio motor já faria (o `cdn-cgi/trace` da Cloudflare para conferir o IP, e o `warp-cli` local).

## Requisitos

- Node.js 18 ou superior (desenvolvido e testado no Node 26, Windows 11).
- Cloudflare WARP instalado e com o cliente (`warp-cli`). No Windows o caminho padrão é `C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe`; no macOS/Linux o `warp-cli` precisa estar no `PATH`.
- Um ou mais apps da família OpenCode abertos com o serviço local ativo (é ele que o app e o terminal usam; o AutoWARP conversa com esse serviço). O SpikerCode tem um passo extra: a trava de espera em `provider-limits.json` é limpa antes do reenvio.

## Baixar o executável (Windows, sem instalar nada)

Baixe o **AutoWarp.exe** em [Releases](https://github.com/ckfranckk/autowarp/releases/latest) e abra com dois cliques. Não aparece janela: o ícone entra na bandeja do sistema (perto do relógio, junto dos apps em segundo plano) e o vigia já começa **ativo**.

- Ícone ciano = ativo. Cinza = desativado.
- Botão direito no ícone: **Desativar/Ativar**, **Configurações…**, **Abrir log**, **Abrir pasta de dados**, **Mostrar notificações**, **Iniciar com o Windows**, **Sair**.
- **Configurações…** abre o painel de configuração: **estratégia** de saída (Só WARP / WARP primeiro, proxy depois de N tentativas sem progresso / Só proxy), a lista de **proxies** (um por linha, `http://` ou `https://`, com `usuario:senha@` se precisar), **tentativas no WARP antes de passar ao proxy** e **minutos sem limite para voltar ao WARP**. Ao salvar, o motor recarrega a config sozinho em poucos segundos, sem reiniciar nada.
- **Abrir log** (ou clique no aviso) abre o visualizador de log embutido, sem abrir o Bloco de Notas: janela escura e leve com filtros **Tudo / Trocas de IP / Erros e avisos / Sistema** (com contagem), busca por texto (ignora acentos e aceita vários termos), cores por tipo de evento (troca de IP em andamento, sucesso, aviso, erro), cópia da linha selecionada (`Ctrl+C`), `F5` para recarregar, **Ao vivo** ligado por padrão e botão **Abrir pasta**. `Esc` limpa a busca ou fecha a janela. Mostra as últimas 4000 linhas do `autowarp.log`.
- Avisos pequenos no canto inferior direito da tela quando há algo a mostrar: **Rotacionando IP...**, **IP rotacionado** (com o novo IP) ou **Falha ao rotacionar IP** (com o motivo), além do limite detectado e da continuação enviada. Aparecem só na hora do evento, somem sozinhos e não roubam o foco; clique para abrir o visualizador de log.
- Para desligar esses avisos: botão direito no ícone → desmarque **Mostrar notificações** (a escolha fica salva em `%LOCALAPPDATA%\autowarp\prefs.json`).
- Duplo clique no ícone alterna ativar/desativar.
- Para sair de vez: botão direito → **Sair**.
- Não precisa de Node nem de runtime extra: usa o .NET Framework 4.x que já vem no Windows 10/11. Só o [Cloudflare WARP](https://1.1.1.1/) instalado é obrigatório.
- Usa os mesmos arquivos de estado/log/config da versão CLI (`%LOCALAPPDATA%\autowarp\`). Não rode o `AutoWarp.exe` e o daemon Node ao mesmo tempo.

Para compilar você mesmo:

```powershell
python tools\make_icon.py
powershell -ExecutionPolicy Bypass -File exe\build.ps1
```

Gera `dist\AutoWarp.exe` (csc do Visual Studio Build Tools ou o `csc.exe` do .NET Framework 4.x; fontes em `exe\AutowarpTray.cs`, `exe\LogViewer.cs` e `exe\ConfigForm.cs`, só bibliotecas do próprio Windows).

## Instalação (CLI em Node)

```bash
git clone https://github.com/ckfranckk/autowarp.git
cd autowarp
npm link
```

`npm link` instala o comando `autowarp` no PATH (Windows, Linux e macOS) via campo `bin` do `package.json`.

No Windows sem `npm link`: adicione a pasta clonada ao `PATH` e use `autowarp.cmd` (ele chama `node` no `autowarp.mjs` ao lado), ou copie `autowarp.cmd` e `autowarp.mjs` juntos para uma pasta que já esteja no `PATH` (ex.: `%USERPROFILE%\.local\bin`).

Sem instalar nada, dá para rodar direto: `node autowarp.mjs status`.

## Uso

Em qualquer terminal:

```
autowarp            liga o vigia em segundo plano (alias de start)
autowarp stop       desliga
autowarp restart    desliga e liga
autowarp status     estado, serviços vigiados, WARP e últimos eventos
autowarp scan       só examina (serviços ativos + limites recentes), não age
autowarp log [n]    últimas n linhas do log (padrão 40)
autowarp run        primeiro plano, para depurar (Ctrl+C encerra)
```

Fica ligado até `autowarp stop` (ou reinício do PC; rode `autowarp` de novo).

## O que ele faz quando o limite aparece

1. Lê `GET /api/session` + `/api/session/{id}/message?order=desc` de cada serviço achado. O erro de limite real do opencode zen é a mensagem `idle` com `outcome: "failed"` ou a `assistant` com `finish: "error"`, ambas com `error.type: "provider.free-limit"` / `FreeUsageLimitError` / "Free usage limit reached".
2. Também reconhece as travas de espera do SpikerCode ("O provedor atingiu um limite...", "Provedor em espera até...") e, antes de reenviar, apaga o registro do provedor em `%APPDATA%\ai.spikercode.desktop\state\provider-limits.json` (o plugin de limites bloqueia o provedor até o prazo gravado; sem limpar, a continuação seria recusada).
3. Troca o IP: pega o IP atual pelo `cdn-cgi/trace` da Cloudflare, desconecta e reconecta o WARP (`warp-cli`), confirma que o tráfego está no WARP e que o IP mudou. Se o WARP voltar com o mesmo IP, repete (até 12 reconexões por rodada; se falhar, tenta de novo a cada 15 s, sem desistir até `autowarp stop`). Se o WARP estava desligado (Internet normal), conecta e usa o primeiro IP WARP como novo. Se o cliente estava conectado mas o `trace` mostrava `warp=off` (modo proxy/DoH: o túnel não carrega o tráfego do CLI, então o IP não mudaria), ele roda `warp-cli mode warp` uma vez e reconecta antes de trocar — a partir daí a máquina inteira sai pelo túnel WARP (para desligar isso, `"ensureTunnelMode": false` na config). No tray, um aviso pequeno no canto inferior direito mostra **Rotacionando IP...** e depois **IP rotacionado** (ou o erro) — desligável em **Mostrar notificações** no menu do ícone.
4. Envia `POST /api/session/{id}/prompt` com `{"text": "Continue de onde você parou..."}` na mesma sessão. Antes, confere que o usuário não mandou outra mensagem depois do erro (se mandou, não interfere) e espera a sessão ficar ociosa.
5. Se a continuação bater no limite de novo, é um erro novo: troca o IP de novo e reenvia, com backoff progressivo por sessão (4 s, 8 s, ... até 60 s). O backoff zera quando a sessão volta a ter um turno concluído.

Erros que não são limite (sobrecarga do provedor, `provider.rate-limit` genérico, abort do usuário) são ignorados de propósito: rotação de IP não resolve e só gastaria a cota e o túnel.

No arranque, erros com mais de 15 minutos são marcados como vistos e não disparam nada; os demais (inclusive um limite que acabou de bater) disparam.

## Serviços vigiados

Arquivos de credencial procurados (só leitura, a senha nunca é impressa):

- `%USERPROFILE%\.local\state\opencode\service*.json` e `%USERPROFILE%\.config\opencode\service*.json`
- `%APPDATA%\*\xdg\state\opencode\service*.json` e `%APPDATA%\*\xdg\config\opencode\service*.json`
- `$XDG_STATE_HOME/opencode/service*.json` e `$XDG_CONFIG_HOME/opencode/service*.json` (macOS/Linux)

Cada arquivo é testado com `GET /api/info` (Basic `opencode:<password>`); só entra quem responde com o formato da família OpenCode (`paths` + `capabilities`). Isso pega SpikerCode (3086), Archive Code (3088) e qualquer outro fork com serviço local igual, abertos ao mesmo tempo.

## Configuração (opcional)

`config.json` na pasta de estado — sobrescreve os padrões; tudo tem valor padrão:

- Windows: `%LOCALAPPDATA%\autowarp\config.json`
- macOS/Linux: `~/.local/state/autowarp/config.json` (ou `$XDG_STATE_HOME/autowarp/config.json`)

```json
{
  "discovery": "auto",
  "pollMs": 3000,
  "discoveryTtlMs": 15000,
  "recentMinutes": 60,
  "startGraceMinutes": 15,
  "continuation": "Continue de onde você parou. Retome exatamente a tarefa anterior do ponto em que foi interrompida e siga até concluir.",
  "ipProbeUrl": "https://www.cloudflare.com/cdn-cgi/trace",
  "warpCli": "",
  "warpArgs": [],
  "maxRotateAttempts": 12,
  "rotateFailWaitMs": 15000,
  "rotateCooldownMs": 12000,
  "ensureTunnelMode": true,
  "serviceFiles": [],
  "limitsFiles": [],
  "patterns": [],
  "strategy": "warp-then-proxy",
  "proxies": [],
  "warpAttemptsBeforeProxy": 5,
  "proxyReturnMinutes": 60
}
```

`patterns` acrescenta regex ao classificador de limite. `continuation` troca o texto enviado. `serviceFiles`/`limitsFiles` apontam arquivos específicos (e `discovery: "listed"` restringe a descoberta a eles). Estado, log e pid ficam na mesma pasta: `state.json`, `autowarp.log`, `daemon.pid`; a preferência de avisos do tray fica em `prefs.json`.

### Estratégia de saída (v3)

A cota gratuita de alguns provedores é cobrada por **IP de saída** — e os IPs do WARP são divididos com outros usuários, então rodar a rotação nem sempre encontra um IP "virgem". Para esses casos existe a saída por **proxy próprio**:

- `"strategy": "warp-then-proxy"` (padrão) — usa o WARP como sempre; se acumular `warpAttemptsBeforeProxy` tentativas **sem progresso** (troca de IP que falhou ou limite que voltou logo após a continuação), passa a sair pelo primeiro proxy de `proxies` (round-robin quando há mais de um) e, depois de `proxyReturnMinutes` minutos sem nenhum limite, remove o proxy e volta ao WARP.
- `"strategy": "proxy"` — sai pelo proxy desde o primeiro limite e não volta sozinho ao WARP (só mudando a config ou pelo painel).
- `"strategy": "warp"` — comportamento antigo, só WARP.

O egresso do proxy é conferido com um túnel CONNECT até o `ipProbeUrl` antes de ativar; proxies `socks5` são recusados com aviso (use um proxy `http://`/`https://`). Para aplicar, o AutoWARP grava `HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY` no campo `env` de cada `service*.json` da família OpenCode e reinicia o serviço pelo `opencode-cli.exe service restart` — o mesmo mecanismo que o próprio SpikerCode usa. O painel **Configurações…** do tray edita essas chaves; a config é recarregada quente, sem reiniciar o motor.

## Teste

```bash
node test/selftest.mjs      # daemon CLI (Node) — 55 verificações
node test/exe-selftest.mjs  # AutoWarp.exe (precisa de dist/AutoWarp.exe) — 30 verificações
```

Os dois sobem um serviço OpenCode falso, um `warp-cli` falso (IPs roteirizados) e um **proxy HTTP real** (túnel CONNECT): continuação só depois do IP novo, insistência até o IP mudar, trava de limite removida, estado gravado, reinício sem duplicar, WARP desligado sendo ligado, WARP em modo proxy sendo posto em modo túnel, limite repetido exigindo nova troca, erro de sobrecarga ignorado, troca para o proxy após tentativas sem progresso (com volta automática ao WARP), estratégia só-proxy sem tocar o WARP, recarga quente da config e o painel **Configurações…** salvando o `config.json` (via reflexão, no exe).

## Licença

MIT — veja `LICENSE`.
