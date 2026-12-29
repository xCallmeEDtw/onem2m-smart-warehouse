/* =====================================================================
   WarehouseDB - 智慧倉儲調度系統 資料庫建立腳本
   使用方式：在 SQL Server 物件總管對 WarehouseDB 開「新增查詢」，
            貼上本檔全部內容後執行（Ctrl+Shift+E）。
   可重複執行：會先刪除舊資料表再重建，並寫入初始資料。
   ===================================================================== */

/* ---------- 0. 刪除舊資料表（依相依順序反向刪除） ---------- */
DROP TABLE IF EXISTS [dbo].[EventLogs];
DROP TABLE IF EXISTS [dbo].[PlanSteps];
DROP TABLE IF EXISTS [dbo].[Plans];
DROP TABLE IF EXISTS [dbo].[DispatchTasks];
DROP TABLE IF EXISTS [dbo].[Cargos];
DROP TABLE IF EXISTS [dbo].[Devices];
DROP TABLE IF EXISTS [dbo].[NodeEdges];
DROP TABLE IF EXISTS [dbo].[Nodes];
GO

/* ---------- 1. Nodes：倉儲拓撲節點 ---------- */
CREATE TABLE [dbo].[Nodes]
(
    [NodeId]    NVARCHAR (10) NOT NULL PRIMARY KEY,        -- 例：d, a1, s3（小寫，對應 PDDL 物件名）
    [Label]     NVARCHAR (20) NOT NULL,                    -- 顯示名稱，例：走道1
    [NodeType]  NVARCHAR (10) NOT NULL
        CONSTRAINT [CK_Nodes_Type] CHECK ([NodeType] IN (N'dock', N'hub', N'aisle', N'slot', N'charger')),
    [X]         INT           NOT NULL,                    -- 地圖座標（格）
    [Y]         INT           NOT NULL,
    [IsBlocked] BIT           NOT NULL DEFAULT 0           -- 是否有障礙
);

/* ---------- 2. NodeEdges：節點連線（無向，存一次） ---------- */
CREATE TABLE [dbo].[NodeEdges]
(
    [EdgeId]     INT IDENTITY (1, 1) NOT NULL PRIMARY KEY,
    [FromNodeId] NVARCHAR (10) NOT NULL
        CONSTRAINT [FK_NodeEdges_From] REFERENCES [dbo].[Nodes] ([NodeId]),
    [ToNodeId]   NVARCHAR (10) NOT NULL
        CONSTRAINT [FK_NodeEdges_To] REFERENCES [dbo].[Nodes] ([NodeId]),
    CONSTRAINT [UQ_NodeEdges] UNIQUE ([FromNodeId], [ToNodeId])
);

/* ---------- 3. Devices：場域設備（對應 oneM2M AE） ---------- */
CREATE TABLE [dbo].[Devices]
(
    [DeviceId]      NVARCHAR (20)  NOT NULL PRIMARY KEY,    -- 例：heavy01
    [AeName]        NVARCHAR (50)  NOT NULL,                -- 例：AE_AGV_Heavy01
    [Kind]          NVARCHAR (10)  NOT NULL
        CONSTRAINT [CK_Devices_Kind] CHECK ([Kind] IN (N'AGV', N'Camera', N'Dock')),
    [Capability]    NVARCHAR (10)  NULL                     -- AGV 載重等級：heavy / light
        CONSTRAINT [CK_Devices_Cap] CHECK ([Capability] IS NULL OR [Capability] IN (N'heavy', N'light')),
    [Battery]       INT            NULL
        CONSTRAINT [CK_Devices_Battery] CHECK ([Battery] IS NULL OR ([Battery] BETWEEN 0 AND 100)),
    [CurrentNodeId] NVARCHAR (10)  NULL
        CONSTRAINT [FK_Devices_Node] REFERENCES [dbo].[Nodes] ([NodeId]),
    [Status]        NVARCHAR (20)  NOT NULL DEFAULT N'offline',   -- idle / busy / offline / error
    [ResourcePath]  NVARCHAR (200) NULL,                    -- oneM2M 資源路徑
    [LastSeen]      DATETIME2      NULL                     -- 最後一次收到狀態的時間
);

/* ---------- 4. Cargos：貨物 ---------- */
CREATE TABLE [dbo].[Cargos]
(
    [CargoId]        NVARCHAR (20)  NOT NULL PRIMARY KEY,   -- 例：box1, pallet9
    [WeightClass]    NVARCHAR (10)  NOT NULL
        CONSTRAINT [CK_Cargos_Weight] CHECK ([WeightClass] IN (N'light', N'heavy')),
    [Description]    NVARCHAR (100) NULL,
    [CurrentNodeId]  NVARCHAR (10)  NULL                    -- 放在哪個節點（被搬運中則為 NULL）
        CONSTRAINT [FK_Cargos_Node] REFERENCES [dbo].[Nodes] ([NodeId]),
    [HeldByDeviceId] NVARCHAR (20)  NULL                    -- 被哪台 AGV 搬運中
        CONSTRAINT [FK_Cargos_Device] REFERENCES [dbo].[Devices] ([DeviceId])
);

/* ---------- 5. DispatchTasks：使用者下達的調度任務 ---------- */
CREATE TABLE [dbo].[DispatchTasks]
(
    [TaskId]        INT IDENTITY (1, 1) NOT NULL PRIMARY KEY,
    [Instruction]   NVARCHAR (500) NOT NULL,                -- 自然語言指令
    [GoalPddl]      NVARCHAR (MAX) NULL,                    -- LLM 轉譯出的 goal
    [Status]        NVARCHAR (20)  NOT NULL DEFAULT N'Pending',
        -- Pending / Planning / Executing / Completed / Intercepted / Rejected / Failed
    [ResultMessage] NVARCHAR (500) NULL,
    [CreatedAt]     DATETIME2      NOT NULL DEFAULT SYSDATETIME(),
    [FinishedAt]    DATETIME2      NULL
);

/* ---------- 6. Plans：每次規劃的結果（一個任務可重新規劃多次） ---------- */
CREATE TABLE [dbo].[Plans]
(
    [PlanId]        INT IDENTITY (1, 1) NOT NULL PRIMARY KEY,
    [TaskId]        INT            NOT NULL
        CONSTRAINT [FK_Plans_Task] REFERENCES [dbo].[DispatchTasks] ([TaskId]) ON DELETE CASCADE,
    [Attempt]       INT            NOT NULL DEFAULT 1,      -- 第幾次規劃（重新規劃會 +1）
    [ProblemPddl]   NVARCHAR (MAX) NULL,
    [IsSolvable]    BIT            NOT NULL DEFAULT 0,
    [PlannerStatus] NVARCHAR (20)  NULL,                    -- SOLVED / UNSOLVABLE / ERROR
    [SyncMs]        INT            NULL,                    -- 狀態同步耗時
    [LlmMs]         INT            NULL,                    -- LLM 轉譯耗時
    [PlanMs]        INT            NULL,                    -- 求解耗時
    [CreatedAt]     DATETIME2      NOT NULL DEFAULT SYSDATETIME()
);

/* ---------- 7. PlanSteps：計畫的每一步 ---------- */
CREATE TABLE [dbo].[PlanSteps]
(
    [StepId]       INT IDENTITY (1, 1) NOT NULL PRIMARY KEY,
    [PlanId]       INT            NOT NULL
        CONSTRAINT [FK_PlanSteps_Plan] REFERENCES [dbo].[Plans] ([PlanId]) ON DELETE CASCADE,
    [Seq]          INT            NOT NULL,                 -- 第幾步
    [ActionName]   NVARCHAR (20)  NOT NULL,                 -- move / pick / drop / charge
    [DeviceId]     NVARCHAR (20)  NULL
        CONSTRAINT [FK_PlanSteps_Device] REFERENCES [dbo].[Devices] ([DeviceId]),
    [Args]         NVARCHAR (200) NOT NULL,                 -- 例：heavy01 a2 a3
    [Status]       NVARCHAR (20)  NOT NULL DEFAULT N'Pending',  -- Pending / Sent / Done / Failed / Aborted
    [SentAt]       DATETIME2      NULL,
    [AckAt]        DATETIME2      NULL,
    [ErrorMessage] NVARCHAR (300) NULL
);

/* ---------- 8. EventLogs：事件紀錄（障礙、攔截、重新規劃…） ---------- */
CREATE TABLE [dbo].[EventLogs]
(
    [EventId]   INT IDENTITY (1, 1) NOT NULL PRIMARY KEY,
    [EventType] NVARCHAR (20)  NOT NULL,                    -- obstacle / intercept / replan / reject / info
    [NodeId]    NVARCHAR (10)  NULL
        CONSTRAINT [FK_EventLogs_Node] REFERENCES [dbo].[Nodes] ([NodeId]),
    [TaskId]    INT            NULL
        CONSTRAINT [FK_EventLogs_Task] REFERENCES [dbo].[DispatchTasks] ([TaskId]) ON DELETE SET NULL,
    [Message]   NVARCHAR (500) NOT NULL,
    [CreatedAt] DATETIME2      NOT NULL DEFAULT SYSDATETIME()
);
GO

/* =====================================================================
   初始資料（與 python\warehouse_config.json 一致）
   ===================================================================== */
INSERT INTO [dbo].[Nodes] ([NodeId], [Label], [NodeType], [X], [Y]) VALUES
 (N'd',  N'進貨區',  N'dock',    0, 1),
 (N'h1', N'轉運點1', N'hub',     1, 1),
 (N'a1', N'走道1',   N'aisle',   2, 1),
 (N'a2', N'走道2',   N'aisle',   3, 1),
 (N'a3', N'走道3',   N'aisle',   4, 1),
 (N'a4', N'走道4',   N'aisle',   5, 1),
 (N'h2', N'轉運點2', N'hub',     6, 1),
 (N'c',  N'充電站',  N'charger', 7, 1),
 (N's1', N'儲位S1',  N'slot',    2, 0),
 (N's2', N'儲位S2',  N'slot',    3, 0),
 (N's3', N'儲位S3',  N'slot',    4, 0),
 (N's4', N'儲位S4',  N'slot',    5, 0);

INSERT INTO [dbo].[NodeEdges] ([FromNodeId], [ToNodeId]) VALUES
 (N'd', N'h1'), (N'h1', N'a1'), (N'a1', N'a2'), (N'a2', N'a3'), (N'a3', N'a4'),
 (N'a4', N'h2'), (N'h2', N'c'),
 (N'a1', N's1'), (N'a2', N's2'), (N'a3', N's3'), (N'a4', N's4');

INSERT INTO [dbo].[Devices] ([DeviceId], [AeName], [Kind], [Capability], [Battery], [CurrentNodeId], [Status], [ResourcePath]) VALUES
 (N'heavy01',  N'AE_AGV_Heavy01',  N'AGV',    N'heavy', 80,   N'a2', N'offline', N'/id-mn/cse-mn/AE_AGV_Heavy01'),
 (N'light02',  N'AE_AGV_Light02',  N'AGV',    N'light', 90,   N'h1', N'offline', N'/id-mn/cse-mn/AE_AGV_Light02'),
 (N'cameraA',  N'AE_Camera_ZoneA', N'Camera', NULL,     NULL, NULL,  N'offline', N'/id-mn/cse-mn/AE_Camera_ZoneA'),
 (N'dock',     N'AE_Cargo_Dock',   N'Dock',   NULL,     NULL, N'd',  N'offline', N'/id-mn/cse-mn/AE_Cargo_Dock');

INSERT INTO [dbo].[Cargos] ([CargoId], [WeightClass], [Description], [CurrentNodeId]) VALUES
 (N'box1',    N'light', N'小紙箱',       N'd'),
 (N'box2',    N'light', N'小紙箱',       N'd'),
 (N'pallet9', N'heavy', N'重型棧板',     N'd'),
 (N'crate0',  N'light', N'已入庫的木箱', N's1');
GO

/* 確認結果 */
SELECT N'Nodes' AS [Table], COUNT(*) AS [Rows] FROM [dbo].[Nodes]
UNION ALL SELECT N'NodeEdges', COUNT(*) FROM [dbo].[NodeEdges]
UNION ALL SELECT N'Devices',   COUNT(*) FROM [dbo].[Devices]
UNION ALL SELECT N'Cargos',    COUNT(*) FROM [dbo].[Cargos];
