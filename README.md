# AutoWARP

Troca o IP do Cloudflare WARP e reenvia a continuação quando qualquer CLI da família OpenCode (OpenCode, SpikerCode, Archive Code, LarpCode e forks) bate no limite de uso gratuito. Funciona para todas ao mesmo tempo: vigia os serviços locais de cada uma pelo mesmo HTTP delas próprias (`/api/info`, `/api/session`), então a sessão continuada é a mesma que está aberta no terminal.

Só usa a biblioteca padrão do Node. Nada é enviado para fora da máquina tirando as chamadas que o próprio motor já faria (o `cdn-cgi/trace` da Cloudflare para conferir o IP, e o `warp-cli` local).

## Requisitos

- Node.js 18 ou superior (desenvolvido e testado no Node 26, Windows 11).
- Cloudflare WARP instalado e com o cliente (`warp-cli`). No Windows o caminho padrão é `C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe`; no macOS/Linux o `warp-cli` precisa estar no `PATH`.
- Um ou mais apps da família OpenCode abertos com o serviço local ativo (é ele que o app e o terminal usam; o AutoWARP conversa com esse serviço). O SpikerCode tem um passo extra: a trava de espera em `provider-limits.json` é limpa antes do reenvio.

## Instalação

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
3. Troca o IP: pega o IP atual pelo `cdn-cgi/trace` da Cloudflare, desconecta e reconecta o WARP (`warp-cli`), confirma que o tráfego está no WARP e que o IP mudou. Se o WARP voltar com o mesmo IP, repete (até 12 reconexões por rodada; se falhar, tenta de novo a cada 15 s, sem desistir até `autowarp stop`). Se o WARP estava desligado (Internet normal), conecta e usa o primeiro IP WARP como novo. Se o cliente estava conectado mas o `trace` mostrava `warp=off` (modo proxy/DoH: o túnel não carrega o tráfego do CLI, então o IP não mudaria), ele roda `warp-cli mode warp` uma vez e reconecta antes de trocar — a partir daí a máquina inteira sai pelo túnel WARP (para desligar isso, `"ensureTunnelMode": false` na config).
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
  "patterns": []
}
```

`patterns` acrescenta regex ao classificador de limite. `continuation` troca o texto enviado. `serviceFiles`/`limitsFiles` apontam arquivos específicos (e `discovery: "listed"` restringe a descoberta a eles). Estado, log e pid ficam na mesma pasta: `state.json`, `autowarp.log`, `daemon.pid`.

## Teste

```bash
node test/selftest.mjs
```

Sobe um serviço OpenCode falso e um `warp-cli` falso (IPs roteirizados) e verifica 29 pontos: envio da continuação só depois do IP novo, insistência até o IP mudar, trava de limite removida, estado gravado, reinício sem duplicar, WARP desligado sendo ligado, WARP em modo proxy sendo posto em modo túnel, limite repetido exigindo nova troca e erro de sobrecarga ignorado.

## Licença

MIT — veja `LICENSE`.
