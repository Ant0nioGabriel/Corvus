# Corvus

Plataforma desktop de comunicação em tempo real com suporte a chat de texto, notas de voz, canais de voz com supressão de ruído, câmera e compartilhamento de tela.

## Tecnologias

* **Cliente Desktop:** .NET 10, Avalonia UI 12, CommunityToolkit.Mvvm
* **Áudio e Vídeo:** PortAudioSharp2, Concentus (Opus), RRNoise.NET, DXGI Screen Capture
* **Empacotamento / Updates:** Velopack
* **Servidor:** ASP.NET Core (.NET 10), Npgsql
* **Banco de Dados e Infraestrutura:** PostgreSQL 17, pgAdmin 4, Docker Compose

## Estrutura do Projeto

```text
Corvus/
├── Assets/              # Ícones e efeitos sonoros (.wav)
├── Audio/               # Captura, reprodução, monitoramento e efeitos de áudio
├── Corvus.Server/       # Backend ASP.NET Core e integração com PostgreSQL
├── Models/              # Modelos de dados (canais, mensagens, dispositivos, nós)
├── Network/             # Cliente de rede e gerenciamento de sessão
├── Services/            # Serviços de configuração do cliente
├── Video/               # Captura de câmera e compartilhamento de tela (DXGI)
├── ViewModels/          # Lógica de apresentação (MVVM)
├── Views/               # Interfaces gráficas Avalonia (.axaml)
├── .env.example         # Modelo de variáveis de ambiente
├── Corvus.csproj        # Projeto do cliente desktop
└── docker-compose.yml   # Orquestração do servidor, PostgreSQL e pgAdmin
```

## Pré-requisitos

* [.NET 10 SDK](https://dotnet.microsoft.com/download)
* [Docker](https://www.docker.com/) e Docker Compose

## Como Executar

### 1. Configurar variáveis de ambiente
Crie o arquivo `.env` na raiz a partir do modelo:
```bash
cp .env.example .env
```

### 2. Subir o Servidor e Banco de Dados (Docker)
```bash
docker compose up -d --build
```
* **Servidor:** `http://localhost:5050`
* **pgAdmin:** `http://localhost:5051`
* **PostgreSQL:** `localhost:5432`

### 3. Executar o Cliente Desktop
Em outro terminal, inicie a aplicação cliente:
```bash
dotnet run --project Corvus.csproj
```

## Variáveis de Ambiente

| Variável | Descrição | Padrão (`.env.example`) |
| :--- | :--- | :--- |
| `POSTGRES_USER` | Usuário do banco PostgreSQL | `corvus` |
| `POSTGRES_PASSWORD` | Senha do banco PostgreSQL | `corvus_secret_password` |
| `POSTGRES_DB` | Nome do banco de dados | `corvus_db` |
| `PGADMIN_DEFAULT_EMAIL` | E-mail de acesso ao pgAdmin | `admin@corvus.local` |
| `PGADMIN_DEFAULT_PASSWORD` | Senha de acesso ao pgAdmin | `admin` |
| `CORVUS_AUTH_SECRET` | Chave secreta de autenticação do servidor | `troque_por_uma_chave_segura` |

## Deploy (Render)

O servidor é implantado automaticamente via Docker utilizando o arquivo `render.yaml`:
* **Porta padrão no container:** `10000` (definida no `Dockerfile`)
* **Health Check:** `/health`
* **Auto-Update (Velopack):** O build empacota `publish/CorvusSetup.exe` e os artefatos de `releases/` na rota `/updates` do servidor.
* **Variáveis adicionais em produção:** `CORVUS_ADMIN_EMAIL`