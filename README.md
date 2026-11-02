# 🐦‍⬛ Corvus

**Corvus** é uma plataforma Open Source de comunicação em tempo real (Voz, Vídeo, Transmissão de Tela com Áudio e Chat Rico) construída em **.NET 10** e **Avalonia UI**, com layout e experiência inspirados no Discord e supressão de ruído neural integrada via **RNNoise**.

---

## ☁️ Hospedar Servidor 24/7 na Nuvem (Para usar com o PC desligado)

O projeto inclui o servidor oficial **[`Corvus.Server`](./Corvus.Server)** (uma *Selective Forwarding Unit — SFU* leve via WebSockets) que consome apenas `~30 MB` de RAM e já possui **persistência de canais e histórico de mensagens (`corvus-server-state.json`)** além de **auto-keep-alive** para planos gratuitos de nuvem.

### Opção 1: Deploy Gratuito com 1 Clique no Render.com (Recomendado)

Clique no botão abaixo ou conecte seu repositório no [Render.com](https://dashboard.render.com/blueprints):

[![Deploy to Render](https://render.com/images/deploy-to-render-button.svg)](https://render.com/deploy)

1. Crie uma conta gratuita em **[render.com](https://render.com)** entrando com o seu **GitHub**.
2. No painel do Render, clique em **New +** -> **Blueprint** (ou **Web Service**) e selecione este repositório.
3. O Render lerá automaticamente o arquivo [`render.yaml`](./render.yaml) e o [`Corvus.Server/Dockerfile`](./Corvus.Server/Dockerfile) e colocará seu servidor no ar 24/7 com `HTTPS / WSS` seguro.
4. Copie a URL gerada pelo Render (ex: `corvus-server-xxxx.onrender.com`).
5. No aplicativo **Corvus**, clique na **Engrenagem (`⚙️`)** no canto inferior esquerdo, cole o endereço em **Endereço do Servidor** e clique em **Salvar e Reconectar**!

### Opção 2: Self-Hosting com Docker (`docker compose`)

Qualquer pessoa pode hospedar seu próprio servidor Corvus em uma VPS (Oracle Cloud Free Tier, DigitalOcean, Linux ou Windows Server) com um único comando:

```bash
docker compose up -d --build
```

---

## ✨ Funcionalidades Principais

* **🎙️ Voz em Tempo Real + Supressão de Ruído Neural (`RNNoise`):**
  * Captura e reprodução em `48 kHz` com filtro de IA em tempo real para remover barulhos de teclado, ventoinha e palmas.
  * Popup idêntico ao do Discord com medidor de teste de microfone de 17 barras e anel verde dinâmico ao redor do avatar de quem está falando.
* **🖥️ Compartilhamento de Tela e Aplicativos com Áudio (`WASAPI Loopback`):**
  * Seletor de janelas e monitores com miniaturas ao vivo, presets (*Jogos* / *Texto mais claro* / *Manual*), `720p` / `1080p` e `30` / `60 FPS`.
  * Controle independente de volume e mute da transmissão para quem está assistindo (`👁️ Assistir transmissão`).
* **💬 Chat Rico Estilo Discord (`#geral` e `#musga`):**
  * Envio de **Imagens inline** (`.png`, `.jpg`, `.webp`, `.gif`) e **Cartões de Arquivos** (`.jar`, `.zip`, `.pdf`, etc.).
  * **Mensagens de Voz no Chat (Voice Notes):** Grave áudios com RNNoise (`🎙️`) e reproduza direto no card de ondas sonoras (`▶`).
  * **Histórico Persistente no Servidor:** Amigos que entrarem depois (mesmo com o seu PC desligado) recebem automaticamente o histórico recente de mensagens e os canais criados.
* **📹 Câmera / Webcam na Chamada:**
  * Suporte a captura de webcam via `avicap32.dll` com fallback animado a `30 FPS`.
* **👥 Sistema de Amigos e Mensagens Diretas (`DM`):**
  * Lista de amigos online e conversas privadas (`@usuario`) roteadas exclusivamente entre os dois participantes.

---

## 🚀 Como Rodar no Computador (Desenvolvimento)

### Pré-requisitos
* [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Executar o Cliente Desktop (`Corvus`)
```bash
dotnet run --project Corvus.csproj
```
*(Se o `Corvus` estiver apontando para `localhost:5050`, ele inicia o `Corvus.Server` automaticamente em segundo plano!)*

### Executar o Servidor Manualmente (`Corvus.Server`)
```bash
dotnet run --project Corvus.Server/Corvus.Server.csproj
```
