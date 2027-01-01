# OpenQCY Desktop (MeloBuds N70 & N65)

[![build](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/actions/workflows/build.yml/badge.svg)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/actions/workflows/build.yml)
[![release](https://img.shields.io/github/v/release/LeoMartlns/OpenQCY-Desktop-n65?display_name=tag&sort=semver)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest)
[![licença](https://img.shields.io/github/license/LeoMartlns/OpenQCY-Desktop-n65)](LICENSE)

## Download

[![Baixar para Windows](https://img.shields.io/badge/Baixar-Windows_11_x64-25c98b?style=for-the-badge&logo=windows11&logoColor=white)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest/download/OpenQCY-Desktop-Setup.exe)
[![Baixar para Linux (.deb)](https://img.shields.io/badge/Baixar-Linux_amd64_.deb-25c98b?style=for-the-badge&logo=ubuntu&logoColor=white)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest)

- **Windows 11 (x64):** Baixe e execute `OpenQCY-Desktop-Setup.exe` (autocontido, para o usuário atual, sem precisar do runtime .NET ou administrador) ou use o [ZIP portátil](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest/download/OpenQCY-Desktop-win-x64.zip).
- **Linux (Ubuntu / Debian / Mint / Pop!_OS amd64):** Baixe o arquivo `openqcy-desktop_0.5.2_amd64.deb` em [Releases](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest) e instale com:
  ```bash
  sudo apt install ./openqcy-desktop_0.5.2_amd64.deb
  ```
  Também disponibilizamos o [pacote portátil Linux (.tar.gz)](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases/latest/download/OpenQCY-Desktop-linux-x64.tar.gz) em cada release.

[Todas as versões](https://github.com/LeoMartlns/OpenQCY-Desktop-n65/releases)

> [!NOTE]
> As compilações comunitárias ainda não são assinadas. Confira os downloads com o arquivo `SHA256SUMS.txt` da versão. No Linux, garanta que o serviço `bluetooth` (BlueZ) esteja ativo e os fones próximos ou pareados.

OpenQCY Desktop é um controlador open source para fones QCY no **Windows e Linux**, com suporte ao **QCY MeloBuds N70 (HT18)** e **QCY MeloBuds N65**.

Baseado em [GiorgioRafael/OpenQCY-Desktop](https://github.com/GiorgioRafael/OpenQCY-Desktop) e na implementação do protocolo Jieli do N65 por [MatheusFerreiraS](https://github.com/MatheusFerreiraS/OpenQCY-Desktop-n65) ([PR #6](https://github.com/GiorgioRafael/OpenQCY-Desktop/pull/6)), com suporte adicional ao Vendor ID `32891` (`0x807B`) do N65, interface em Português (Brasil) e Inglês com troca ao vivo, correções de estabilidade para reinício do link BLE no Modo de Jogo / LDAC, descoberta mais rápida para o N65, tooltip dinâmico na bandeja e log de diagnóstico de protocolo integrado.

> [!IMPORTANT]
> Este é um projeto comunitário independente, sem afiliação, endosso ou suporte da QCY ou da Dongguan Hele Electronics Co., Ltd. QCY e MeloBuds são marcas de seus respectivos proprietários.

## Estado do projeto

O OpenQCY Desktop já possui uma implementação real para o QCY MeloBuds N70. Em 3 de agosto de 2026, o aplicativo foi validado no Windows com o vendor ID `23877` e o firmware `L 3.0.13 · R 3.0.13`:

- descoberta BLE ativa pelos dados do fabricante QCY (`0x521C`)
- conexão ao serviço `A001` e respostas por notificações
- leitura real do firmware e das baterias esquerda, direita e do estojo
- reconexão automática pelo endereço de controle salvo localmente, pelo serviço GATT em cache ou pelo próximo anúncio do N70
- inicialização opcional com o Windows, em segundo plano somente pela área de notificação
- interfaces da janela principal e da área de notificação em inglês
- leitura de ANC, modo jogo, modo sono, LDAC, multiponto, vento, volume dos avisos e desligamento automático
- detecção de uso ligada e desligada pela interface do PC, com confirmação lida do fone
- perfil local reaplicado quando o N70 reconecta

![Configurações do OpenQCY Desktop](docs/screenshots/main.png)

![Painel do OpenQCY Desktop na área de notificação](docs/screenshots/tray.png)

Controles cotidianos implementados:

- Bateria dos lados esquerdo e direito e do estojo
- ANC, transparência, modo normal e os cinco modos reais do N70 (adaptativo, ambiente interno, deslocamento, ambiente ruidoso e anti-vento)
- Presets e curva personalizada de múltiplas bandas
- Personalização dos gestos de toque
- Detecção de uso com reaplicação automática ao reconectar
- LDAC, multiponto, modo jogo, modo sono e redução de vento
- Volume dos avisos e desligamento automático

O firmware testado expõe diretamente os gestos e aceita o comando de EQ paramétrico, mas não expõe a característica antiga de presets `0000000B`. Por isso, o OpenQCY libera a curva personalizada de dez bandas e só libera a troca direta de presets quando o firmware realmente oferecer esse canal. Nem todos os comandos foram exercitados em todas as variantes de firmware do N70; capacidades ausentes ficam desativadas, sem envio de bytes presumidos.

Atualização de firmware, conta, telemetria, anúncios e loja estão explicitamente fora do escopo.

## Tecnologia

- C# 14 e .NET 10 LTS
- **Windows:** WinUI 3 / Windows App SDK + APIs Bluetooth GATT do Windows
- **Linux:** Avalonia UI 11 + BlueZ via D-Bus (`Tmds.DBus.Protocol`) + XDG Autostart e bandeja StatusNotifier
- Núcleo compartilhado de protocolo (`OpenQCY.Protocol`) e dispositivo (`OpenQCY.Device`) com MVVM (`CommunityToolkit.Mvvm`)
- Instalador autocontido para Windows 11 (`.exe`), pacote Debian/Ubuntu (`.deb`) e arquivos portáteis

A identidade visual se chama **OpenQCY Glass**: uma interpretação nativa da clareza, profundidade, cantos amplos e expansão contextual das interfaces modernas. Ela usa recursos originais do projeto e não distribui fontes, ícones ou imagens proprietárias.

## Compilação

### Windows

Pré-requisitos: Windows 11, SDK do .NET 10 e Inno Setup 6.7+ (somente para o instalador).

```powershell
dotnet restore -r win-x64
dotnet build -c Debug -p:Platform=x64 -p:RuntimeIdentifier=win-x64
dotnet test tests/OpenQCY.Desktop.Tests.csproj -c Release
pwsh ./scripts/build-installer.ps1 -Version 0.5.0
```

### Linux (Debian / Ubuntu)

Pré-requisitos: SDK do .NET 10, `bluez` e `dpkg-deb`.

```bash
dotnet test tests/Linux/OpenQCY.Linux.Tests.csproj -c Release
dotnet publish Linux/OpenQCY.Linux.csproj -c Release -r linux-x64 --self-contained true -p:Version=0.5.0 -o artifacts/publish-linux
./Linux/packaging/build-deb.sh --version 0.5.0 --publish-dir artifacts/publish-linux --output-dir artifacts/deb
```

No Linux você também pode rodar o diagnóstico CLI via BlueZ diretamente:

```bash
openqcy-desktop --probe
openqcy-desktop --probe --game-mode on
```

> [!TIP]
> **Dica de estabilidade BLE no Linux (adaptadores MediaTek / combo Wi-Fi+BT):** O kernel Linux usa por padrão um timeout de supervisão BLE muito curto (**420 ms**, contra 4–5 s no Windows/Android). Se o canal BLE de controle cair com `Connection Timeout (0x08)` enquanto o áudio A2DP toca, o OpenQCY pausa automaticamente as reconexões em segundo plano e reconecta sob demanda ao clicar em qualquer controle — e você pode eliminar o timeout de 420 ms no sistema adicionando no `/etc/bluetooth/main.conf`:
> ```ini
> [LE]
> ConnectionSupervisionTimeout=400
> ```
> Depois reinicie o serviço: `sudo systemctl restart bluetooth`. Os logs de diagnóstico (sem endereços MAC) ficam salvos em `~/.config/openqcy-desktop/app.log`.

O GitHub Actions gera todas as distribuições (Windows e Linux) automaticamente. Enviar uma tag semântica como `v0.5.0` publica o `.deb`, o `.tar.gz` portátil Linux, o instalador Windows, o ZIP portátil Windows e o `SHA256SUMS.txt` no GitHub Releases. Consulte o [guia de lançamento](docs/releasing.md), a [arquitetura](docs/architecture.md), a [pesquisa do protocolo](docs/protocol-research.md) e a [linha de base de desempenho](docs/performance.md).

## Segurança

O OpenQCY Desktop nunca tenta adivinhar nem testar comandos por força bruta. Um comando precisa ter evidência pública de interoperabilidade ou uma captura anonimizada de hardware pertencente ao usuário, testes determinísticos e confirmação por leitura antes de ser liberado. Consulte a evidência exata em [pesquisa do protocolo](docs/protocol-research.md).

## Licença

[MIT](LICENSE)
