# 基於 oneM2M 語意描述與 LLM+PDDL 之智慧倉儲調度系統

以 oneM2M 為核心的智慧倉儲調度系統。管理者輸入一句中文，系統透過 oneM2M 讀取現場狀態，由 LLM 轉成目標、PDDL 規劃器算出計畫，再把指令下發給多台 AGV。

> 物聯網核心網路技術 期末專題｜[Demo 影片](https://youtu.be/eKDygCnEUP4)

---

## 📁 專案結構

```
.
├── WarehouseMvc/              # 調度中心：ASP.NET Core MVC 網站（IN-AE）
│   ├── Controllers/           # 任務、控制台、節點／設備／貨物管理
│   ├── Services/              # oneM2M 客戶端、狀態同步、PDDL 產生、計畫執行
│   ├── Models/  Data/         # 資料表類別與 EF Core DbContext
│   └── Views/                 # 網頁畫面
├── database/
│   └── WarehouseDB.sql        # 建立資料表與初始資料
├── python/
│   ├── cse_in/  cse_mn/       # IN-CSE、MN-CSE 的設定檔（ACME oneM2M CSE）
│   ├── devices/               # 虛擬設備（AGV、攝影機、卸貨區）與模擬器視窗
│   ├── planner/               # 規劃服務：LLM 轉目標 + Fast Downward 求解
│   ├── warehouse_config.json  # 倉庫地圖、設備與貨物設定
│   ├── requirements.txt       # Python 套件
│   └── start_all.ps1          # 一鍵啟動 Python 端
└── README.md                  # 本說明
```

| 程式 | 位址 | 啟動方式 |
|---|---|---|
| Ollama（本機 LLM `qwen3:8b`） | http://127.0.0.1:11434 | 安裝後自動在背景執行 |
| IN-CSE / MN-CSE（oneM2M 平台） | http://127.0.0.1:8080 / 8081 | `start_all.ps1` |
| 虛擬設備＋模擬器視窗 | http://127.0.0.1:9000 | `start_all.ps1` |
| 規劃服務（LLM＋Fast Downward） | http://127.0.0.1:8000 | `start_all.ps1` |
| **MVC 網站（主程式）** | **http://localhost:5216** | `dotnet run` |

---

## 🚀 使用方式

需要 **Windows 10 / 11**，**不需要 Visual Studio**。第 1 到第 3 步只需做一次，之後每次啟動只要做第 4、5 步。

以下指令都在 **Windows PowerShell** 執行，`<專案目錄>` 請換成你下載後的位置。

### 1. 安裝軟體

| 軟體 | 安裝方式 |
|---|---|
| .NET 10 SDK | `winget install Microsoft.DotNet.SDK.10`，或到[官網](https://dotnet.microsoft.com/download/dotnet/10.0)下載 |
| SQL Server LocalDB | 執行 [SQL Server 2022 Express 安裝程式](https://go.microsoft.com/fwlink/?linkid=2215160)，選「下載媒體」→「LocalDB」，再執行下載到的 `SqlLocalDB.msi` |
| Python **3.11** | 到[官網](https://www.python.org/downloads/release/python-3119/)下載，必須是 3.11 |
| Ollama | 到[官網](https://ollama.com/download)下載，安裝後執行 `ollama pull qwen3:8b`（約 5.2 GB） |

> 已經有 Visual Studio，且裝過「ASP.NET 與網頁程式開發」的人，通常已有 LocalDB，不用再裝。

安裝完**重新開啟 PowerShell**，執行以下指令，允許執行腳本：

```powershell
Set-ExecutionPolicy -Scope CurrentUser RemoteSigned
```

> 出現詢問時輸入 `Y`。
> 如果專案是用「Download ZIP」下載的，還要解除檔案封鎖：`Get-ChildItem -Path "<專案目錄>" -Recurse | Unblock-File`

### 2. 安裝 Python 套件

```powershell
cd "<專案目錄>\python"
py -3.11 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
```

### 3. 建立資料庫

整段複製貼上，按 Enter：

```powershell
cd "<專案目錄>"

function Invoke-Db($db, $sql) {
    $c = New-Object System.Data.SqlClient.SqlConnection "Server=(localdb)\MSSQLLocalDB;Database=$db;Integrated Security=true;Connect Timeout=60"
    $c.Open()
    $cmd = $c.CreateCommand()
    $cmd.CommandText = $sql
    $cmd.ExecuteScalar()
    $c.Close()
}

Invoke-Db "master" "IF DB_ID('WarehouseDB') IS NULL CREATE DATABASE WarehouseDB"
$text = Get-Content "database\WarehouseDB.sql" -Raw -Encoding UTF8
[regex]::Split($text, '(?m)^\s*GO\s*$') | Where-Object { $_.Trim() } | ForEach-Object { [void](Invoke-Db "WarehouseDB" $_) }
Invoke-Db "WarehouseDB" "SELECT COUNT(*) FROM Nodes"
```

最後顯示 `12` 就是建立成功。

> 第一次連線要建立 LocalDB，可能會逾時，等幾秒後重貼一次即可。
> 這段可以重複執行，但會**清空所有任務紀錄**，把資料庫重置回初始狀態。

### 4. 啟動 Python 端

確認右下角系統匣有 Ollama 圖示，然後：

```powershell
cd "<專案目錄>\python"
.\start_all.ps1
```

會跳出 4 個 PowerShell 視窗（`IN-CSE 8080`、`MN-CSE 8081`、`Devices 9000`、`Planner 8000`）和一個**倉庫模擬器視窗**，約 20 秒完成。**這些視窗都不要關。**

### 5. 啟動 MVC 網站

```powershell
cd "<專案目錄>\WarehouseMvc"
dotnet run --launch-profile http
```

第一次執行會自動下載套件，需要網路。看到 `Now listening on: http://localhost:5216` 後，用瀏覽器開啟 **http://localhost:5216**。

首頁的「系統狀態」全部正常即完成。可以到「**調度任務**」→「新增任務」，輸入 `把 box1 放到 s3` 試跑。

> 啟動順序很重要：**先第 4 步（Python 端），再第 5 步（網站）**。
> 要停止網站，在該視窗按 `Ctrl+C`。
> 有 Visual Studio 的人，也可以開啟 `WarehouseMvc.slnx`，選「http」後按 F5。

---

## ⚙️ 環境與版本

| 項目 | 版本 |
|---|---|
| 作業系統 | Windows 10 / 11 |
| .NET | 10.0（ASP.NET Core MVC） |
| NuGet 套件 | Microsoft.EntityFrameworkCore.SqlServer 10.0.0、Microsoft.EntityFrameworkCore.Tools 10.0.0、dotNetRdf 3.5.2、Microsoft.Extensions.AI.OpenAI 11.1.0 |
| 資料庫 | SQL Server Express LocalDB（`(localdb)\MSSQLLocalDB`） |
| Python | 3.11.9 |
| oneM2M CSE | ACME oneM2M CSE（acmecse 2026.5.3） |
| 規劃器 | unified-planning 1.3.0、up-fast-downward（Fast Downward） |
| LLM 套件 | l2p 0.4.1、openai |
| LLM 模型 | Ollama `qwen3:8b`（本機執行，**不需要任何 API 金鑰**） |
| 模擬器 | pygame-ce 2.5.8 |

> `python\planner\config.json` 中的 `"api_key": "ollama"` 只是 Ollama 相容 API 要求的佔位字串，並非真實金鑰。
> 若要更換 LLM 模型，修改同一個檔案的 `"model"` 欄位，並先用 `ollama pull <模型名稱>` 下載。

---

## 👤 作者

P76154024 張景旭

---

## 📄 授權

本專案僅供學術與教育用途。
