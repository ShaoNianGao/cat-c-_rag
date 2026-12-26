# 喵~ c#\_rag


**一个用 C# 构建的开源 RAG 库，可跨平台部署，Alist 增量备份（含有 AIGC 构建）**

![C#](https://img.shields.io/badge/C%23-.NET%208.0-239120?style=flat-square&logo=csharp)
![AstrBot](https://img.shields.io/badge/AstrBot-Plugin-blue?style=flat-square)
![License](https://img.shields.io/badge/License-CC%20BY--NC--SA%204.0-yellow?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux-lightgrey?style=flat-square)

---

**支持本地构建工具**：[AstrBot](https://github.com/Soulter/AstrBot)  
**构建模型**：qwen3.7max  
**遵从开源协议**：[CC BY-NC-SA 4.0](https://creativecommons.org/licenses/by-nc-sa/4.0/deed.zh)（禁止商业化，如需商用请联系原作者获得同意）

---

## hi~

此项目在短时间内快速构建，面对中小型使用场景。纯 C# 构建，没有任何第三方库。

为何构建此项目？解决 Python 库可能的版本问题，并且由于在使用 astrbot 构建知识库时导致出现的一些问题.....所以本人萌发出构建此库，快速上手，增量备份的方式。

**目前版本：1.2.1** 稳定版本，
1.支持多知识库
2.多知识库备份，独立回滚
3.入库数据可打标签，通过标签查询
4.fts加速查询
5.关键词检索（聊天式输入提取关键词，FTS倒排索引召回）
6.入库分块参数可WebUI动态配置
预计后面开发项：
1.支持本地备份，多样云备份接口
2.为数据增加查找权限

v2.0 ** 测试版本
在1.2.1基础上更新了图文混合入库/检索模式，重写了web
---

## 📖 项目介绍

本项目存库会分为 **A 库（文本索引库）** 和 **B 库（二进制向量库）** 的 JSON 集合：

- **A 库（OffsetIndex）**：以 JSON 格式存储每条数据的元信息，包括 `uid`（唯一标识）、`text`（原始文本）、`source`（来源）、`category`（分类）、`chunk_index`（分块序号）、`offset`（在 B 库中的偏移量）等。超出长度阈值则自动分片。
- **B 库（VectorData）**：以紧凑的二进制格式存储 float32 向量数据，按固定步长顺序排列，支持 AVX2 SIMD 加速检索。不支持图片视频等，支持非结构化文档（TXT、PDF、EPUB、DOCX）。
- **C库 （photo Data）**   以紧凑的二进制格式存储图片。
查库所得数据会入 **缓存库（RecallCache）**，下次优先从缓存查。多线程加速异步查询，多线程异步嵌入，嵌入完一次性入库。自动增量备份 Alist，支持下载回滚历史操作。

### 🧩 模块一览

| 模块 | 文件 | 职责 |
|---|---|---|
| **WebSocket 服务** | `RagSystem.Ws.cs` | 核心通信层。HTTP 静态文件服务 + WebSocket 长连接，路由分发 action 到各 handler，内置认证系统（SHA256 + JWT Token） |
| **配置管理** | `RagSystem.Config.cs` | 管理 `config.json`，包含模型配置（嵌入/重排序 API 地址、密钥、模型名称）、服务配置（端口、分片阈值、召回参数、分块参数）、WebUI 配置、Alist 备份配置。支持热更新、字段完整性校验、关键参数同步至内置环境变量供全模块共享 |
| **分片管理（AB 库）** | `RagSystem.Shard.cs` | A 库（OffsetIndex JSON）管理文本元数据与偏移量索引，B 库（VectorData 二进制）管理 float32 向量存储。自动分片（超过阈值创建新分片），向量按需加载/卸载内存，支持增量写入与原子操作。每个知识库独立分片与缓存 |
| **向量检索** | `RagSystem.VectorIndex.cs` | 余弦相似度计算，支持 AVX2 SIMD 硬件加速。暴力搜索 + 可选 deep_search 全量扫描模式。向量维度自动检测 |
| **入库管理** | `RagSystem.Ingest.cs` | 文本分块（chunk_size / chunk_overlap 支持请求级覆盖，未传入时回退环境变量）、多线程并行嵌入、批量写入 AB 库。支持单条/批量/文件级入库，自动文本审核 |
| **关键词检索** | `RagSystem.KeywordExtractor.cs` | 从聊天式输入中提取关键词：中英文停用词过滤、引号内容识别、按"的/是/有/和/与"切分短语、首尾停用词去除。配合 FTS 倒排索引实现无需向量化的快速召回 |
| **召回检索** | `RagSystem.Recall.cs` | 完整召回流水线：文本→向量化→向量检索→重排序。支持 LLM 二次筛选（deep_search）、结果缓存（RecallCache）、统计追踪 |
| **线程管理** | `RagSystem.Thread.cs` | 自定义线程池，支持任务队列、优先级调度、任务取消、并发度动态调整。防止资源耗尽 |
| **非结构化文件** | `RagSystem.Unstructured.cs` | 解析 PDF、EPUB、DOCX 等非结构化文档，提取纯文本内容用于入库 |
| **Alist 备份** | `RagSystem.Backup.cs` | 自动增量备份到 Alist 网盘，支持定时备份、备份列表查询、历史回滚恢复、旧备份清理。按知识库独立备份与回滚 |
| **WebUI 前端** | `webui.html` | 单文件 SPA，包含登录认证、仪表盘、知识库管理、配置面板、备份管理、线程监控等完整功能。入库页面支持动态分块参数，关键词检索一键调用 |

### 📐 存储逻辑

```
rag_data/
├── default/                    # 默认知识库
│   ├── index.json              # MasterIndex 主索引（记录所有分片信息）
│   ├── shard_001/              # 分片目录
│   │   ├── offset_index.json   # A库：文本元数据（uid, text, source, offset...）
│   │   ├── vectors.bin         # B库：float32 向量二进制（按 offset 顺序排列）
│   │   └── fts_index/          # FTS 倒排索引（meta.json + postings.bin）
│   ├── shard_002/
│   │   ├── offset_index.json
│   │   ├── vectors.bin
│   │   └── fts_index/
│   └── recall_cache.json       # 召回缓存（查询结果缓存）
├── kbs/                        # 用户创建的知识库
│   └── {kb_id}/                # 每个知识库独立分片与缓存
│       ├── index.json
│       └── shard_001/...
├── knowledge_bases.json        # 知识库注册表（ID、名称、描述、创建时间）
└── config.json                 # 全局配置
```

### 🧵 线程管理器逻辑

线程管理器采用 **自定义线程池 + 任务队列** 模式：

- **任务入队**：所有耗时操作（嵌入、入库、召回等）封装为 `ThreadTask` 对象入队
- **调度策略**：工作线程从队列中取出任务执行，支持优先级排序
- **并发控制**：可配置最大并发数（默认 CPU 核心数），防止资源耗尽
- **动态调整**：运行时可通过 `thread_adjust` 接口动态增减线程数
- **任务追踪**：每个任务有唯一 ID，支持查询状态、取消操作
- **空闲监控**：向量缓存空闲监控，自动卸载长时间未使用的向量释放内存

---

## 🔄 流程图

### 入库流程

```mermaid
flowchart TD
    A[接收文本/文件] --> B{文件类型?}
    B -->|纯文本| C[文本分块<br/>chunk_size/chunk_overlap]
    B -->|PDF/EPUB/DOCX| D[非结构化解析<br/>提取纯文本]
    D --> C
    C --> E[文本审核<br/>strict/loose/off]
    E -->|通过| F[线程池分配<br/>多线程并行嵌入]
    E -->|拒绝| X[返回错误]
    F --> G[调用嵌入 API<br/>Ollama/百炼]
    G --> H[收集所有向量]
    H --> I[一次性批量写入 AB 库]
    I --> J[A库: 写入 offset_index.json<br/>记录 uid/text/source/offset]
    I --> K[B库: 追加 vectors.bin<br/>float32 向量按序写入]
    J --> L[更新 MasterIndex]
    K --> L
    L --> M[返回入库结果]
```

### 召回流程

```mermaid
flowchart TD
    A[接收查询文本] --> B{检索模式?}
    B -->|关键词检索 keyword_search| C1[关键词提取<br/>停用词过滤/短语切分]
    C1 --> C2[FTS 倒排索引检索]
    C2 --> C3{启用重排序?}
    C3 -->|是| H
    C3 -->|否| K
    B -->|向量检索 recall| B2{缓存命中?}
    B2 -->|是| C[直接返回缓存结果]
    B2 -->|否| D[调用嵌入 API<br/>向量化查询]
    D --> E[加载 B 库向量到内存<br/>按需加载/AVX2加速]
    E --> F[余弦相似度检索<br/>Top-K 暴力搜索]
    F --> G{启用重排序?}
    G -->|是| H[调用重排序 API<br/>Ollama/百炼]
    H --> I{deep_search?}
    G -->|否| I
    I -->|是| J[LLM 二次筛选<br/>语义精排]
    I -->|否| K[返回 Top-K 结果]
    J --> K
    K --> L[写入召回缓存]
    L --> M[返回最终结果]
```

### 备份与回滚流程

```mermaid
flowchart TD
    A[触发备份<br/>定时/手动] --> B[扫描 rag_data 目录]
    B --> C[对比上次备份快照]
    C --> D[仅打包变更文件<br/>增量备份]
    D --> E[上传至 Alist 网盘]
    E --> F[记录备份元信息]

    G[触发回滚] --> H[查询备份列表]
    H --> I[选择目标版本]
    I --> J[从 Alist 下载备份包]
    J --> K[覆盖本地 rag_data]
    K --> L[重新加载索引和向量]
    L --> M[回滚完成]
```

### 图文混合入库流程（v2.0新增）

```mermaid
flowchart TD
    A[接收 ingest_mixed<br/>文本片段与图片] --> B{批次是否为空?}
    B -->|是| X1[返回 EMPTY_BATCH]
    B -->|否| C{当前平台可用图片处理?}
    C -->|非 Windows| X2[返回 IMAGE_UNSUPPORTED_PLATFORM]
    C -->|是| D[逐张图片校验与压缩<br/>解码 → 尺寸校验 → JPEG 重编码]
    D --> E{宽或高超过 1920x1080?}
    E -->|是| X3[整批驳回 IMAGE_TOO_LARGE<br/>不写入任何数据]
    E -->|否| F[文本分块 chunk_size / chunk_overlap]
    F --> G[文本多线程并行嵌入]
    F --> H[图片计算本地感知特征向量<br/>192 维]
    G --> I[同一批次共享 group_id]
    H --> I
    I --> J[A 库: 文本向量<br/>与带 8 字节标头的图片向量]
    I --> K[B 库: 文本原文与图片说明]
    I --> L[C 库: 图片二进制<br/>多张存同一文件并记录偏移量]
    J --> M[写入 offset.index<br/>记录三库偏移量与 vector_kind]
    K --> M
    L --> M
    M --> N[返回入库结果<br/>group_id / text_inserted / image_inserted]
```

图文混合入库把「文本片段」和「图片」当成同一个批次处理：图片先做校验与压缩，任何一张不合规（宽或高超过 1920x1080、输入超过 32MB、无法解码）都会**整批驳回**，不写入任何数据；通过校验后，文本向量与带 8 字节标头的图片向量写入 A 库，文本原文与图片说明写入 B 库，图片二进制写入 C 库并记录偏移量；同一批次的文本条目与图片条目共享一个 `group_id`，检索时靠它互相找回。

### 图文关联召回流程（v2.0新增）

```mermaid
flowchart TD
    A[接收查询] --> B{检索类型?}
    B -->|文本检索 recall| C[查询文本向量化]
    C --> D[只在文本向量中检索<br/>跳过带标头的图片向量]
    D --> E[命中条目按 group_id 查关联图片]
    E --> F{该组有图片?}
    F -->|有| G[结果附带 images 列表<br/>含 /api/rag/image 地址]
    F -->|没有| H[images 为空数组]
    B -->|图片检索 recall_image| I[查询图片校验压缩并向量化]
    I --> J[只在图片向量中检索<br/>跳过文本向量]
    J --> K[命中条目按 group_id 查关联文本]
    K --> L{该组有文本?}
    L -->|有| M[结果附带 texts 列表]
    L -->|没有| N[texts 为空数组]
    G --> O[可选重排序 / 写缓存 / 返回]
    H --> O
    M --> O
    N --> O
```

图文关联召回是「分库检索、按组回填」：文本检索只查文本向量，图片检索只查图片向量，两边互不干扰；命中之后再按 `group_id` 把另一侧的数据回填到结果里。只有文本的批次，文本检索照常返回（`images` 为空），图片检索不会命中它；只有图片的批次反之。

---

## 🛠 使用示例

### Config 配置说明

配置文件为 `config.json`，位于程序同级目录：

```jsonc
{
  "model": {
    // ===== 词嵌入模型 =====
    "embedding_provider": "ollama",        // 嵌入服务提供方: ollama / bailian
    "embedding_api_url": "http://127.0.0.1:11434/api/embeddings",  // 嵌入 API 地址
    "embedding_api_key": "",               // 嵌入 API 密钥（百炼需要）
    "embedding_model_name": "nomic-embed-text",  // 嵌入模型名称

    // ===== 重排序模型 =====
    "rerank_provider": "ollama",           // 重排序服务提供方: ollama / bailian
    "rerank_api_url": "http://127.0.0.1:11434/api/rerank",  // 重排序 API 地址
    "rerank_api_key": "",                  // 重排序 API 密钥
    "rerank_model_name": "ms-marco-MiniLM-L-6-v2"  // 重排序模型名称
  },
  "service": {
    "ws_ip": "0.0.0.0",                   // WebSocket 监听地址
    "ws_port": 8888,                       // WebSocket 端口
    "backup_interval_hours": 24,           // 备份周期（小时）
    "vector_db_shard_threshold": 100000,   // 向量库分片阈值（条数）
    "recall_top_k": 5,                     // 召回条数
    "recall_temperature": 0.7,            // 温度值
    "recall_similarity_threshold": 0.5,    // 相似度阈值
    "chunk_size": 500,                     // 分块大小（字符数）
    "chunk_overlap": 50,                   // 分块重叠（字符数）
    "alist_api_url": "http://127.0.0.1:5244/api",  // Alist API 地址
    "alist_token": "",                     // Alist Token
    "alist_backup_storage_name": "rag_backup",     // 备份存储名
    "alist_backup_remote_path": "/rag_backup",     // 远程备份路径
    "alist_backup_interval_hours": 24      // Alist 备份周期（小时）
  },
  "webui": {
    "enabled": true,                       // 是否开启 WebUI
    "avatar_path": "/assets/avatar.png",   // 头像路径
    "background_path": ""                  // 背景图片路径
  }
}
```

> **说明（v2.0）**：配置文件里已经没有 `password_hash` 字段——密码登录设计已删除，页面与接口都不需要登录；
> 上面的 `ws_ip` / `ws_port` 只是保留字段，当前版本不再起 WebSocket 服务，调用入口是进程内直连与 `POST /api/rag`。
>
> `get_config` 返回的 `data` 由三段组成：`model{embedding_*, rerank_*, embedding_configured, rerank_configured}`、
> `image{max_width, max_height, embedder, vector_dimension}`、`service{…}`（分块/检索参数与 Alist 备份配置，密钥只回传是否已配置的标记）。
> 其中 `image` 段是**运行时常量、不写进 config.json**：`max_width` / `max_height` 是图片尺寸上限（1920x1080，超限整批驳回），
> `embedder` / `vector_dimension` 是当前图片向量化器与维度（本地感知特征 192 维）。

### WebSocket 接口一览

连接地址：`ws://<host>:<port>/ws`

消息格式：
```json
{
  "action": "操作类型",
  "request_id": "可选追踪ID",
  "data": { /* 参数 */ }
}
```

#### 🔧 基础接口

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `ping` | 心跳检测 | 无 | `message` 为 pong，`data` 返回 `server_time` |
| `status` | 系统状态总览 | 无 | `online_clients`、`registered_actions`、`uptime` |
| `list_actions` | 列出所有已注册的 action | 无 | `actions` |

#### 🧠 嵌入（Embedding）

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `test_embedding` | 测试嵌入服务连通性 | 无 | `success`、`provider`、`api_url`、`model_name`、`vector_dimension` |
| `embedding` | 单文本向量化 | `{ "text": "..." }` | `vector`、`vector_dimension`、`text_length` |
| `embedding_batch` | 批量文本向量化 | `{ "texts": ["...", "..."] }` | `vectors`、`count`、`vector_dimension` |

#### 🔄 重排序（Rerank）

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `test_rerank` | 测试重排序服务连通性 | 无 | `success`、`configured`、`reason`、`provider`、`api_url`、`model_name`、`result_count` |
| `rerank` | 对候选文本重排序 | `{ "query": "...", "documents": ["...", "..."], "top_k": "可选" }` | `results[{index, document, score}]`、`configured`；未配置时返回 `type=error`、`error_code=RERANK_NOT_CONFIGURED` |

#### 📥 入库（Ingest）

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `ingest`（别名 `ingest_text`、`ingest_file`） | 文本入库（自动分块+嵌入+写入） | `{ "text": "...", "source": "可选", "kb_id": "可选", "tags": [...], "category": "可选", "chunk_size": "可选", "chunk_overlap": "可选", "force": "可选" }` | `success`、`kb_id`、`inserted`、`skipped`、`total_chunks`、`entries[]` |
| `ingest_batch`（别名 `ingest_files`） | 批量文本入库 | `{ "texts": ["...", "..."] }`（实现只读 `texts`，缺则返回「缺少 texts 数组参数」） | `inserted`、`skipped`、`entries[]` |
| `ingest_single` | 单条原文入库（不分块） | `{ "text": "...", "source": "可选" }` | 入库结果 |

#### 📄 非结构化文件处理

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `file_parse` | 解析非结构化文件 | `{ "file_path": "..." }` | 提取的文本内容 |
| `file_audit` | 文件文本审核 | `{ "text": "...", "mode": "strict/loose/off" }` | 审核结果 |
| `file_ingest`（别名 `parse_and_ingest`） | 文件入库（解析+审核+分块+嵌入+写入） | `{ "file_path": "...", "source": "可选", "kb_id": "可选", "tags": [...] }` | 入库结果 |
| `file_ingest_batch` | 批量文件入库 | `{ "file_paths": ["...", "..."] }` | 批量入库结果 |

#### 🔍 召回检索（Recall）

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `recall` | 完整召回（向量化→检索→重排序→缓存） | `{ "query": "...", "kb_id": "可选", "top_k": "可选", "threshold": "可选", "rerank": true, "use_cache": true, "deep_search": false, "tags": [...] }` | `results[]`、`total`、`elapsed_ms`、`embedding_dim`、`reranked`、`rerank{requested, applied, reason}`；每条结果含 `id`、`text`、`score`、`shard_id`、`source`、`category`、`tags`、`chunk_index`、`total_chunks`、`timestamp`、`kind`、`group_id`、`images[]` |
| `keyword_search`（`extract_only=true` 时即 `extract_keywords`） | 关键词检索（聊天文本→提取关键词→FTS倒排索引召回） | `{ "query": "聊天文本", "kb_id": "可选", "top_k": "可选", "min_score": "可选", "rerank": false, "extract_only": false }` | `keywords[]`、`results[]`、`total`、`elapsed_ms`、`reranked`、`rerank{…}` |
| `recall_direct` | 直接召回（跳过 LLM 与重排序，纯向量检索；调试用，以分片内第一条向量为查询） | `{ "shard_id": "...", "kb_id": "可选", "top_k": "可选" }`（实现只读 `shard_id`，缺则返回「缺少 shard_id 参数」） | `results[]`、`total_candidates`、`elapsed_ms` |
| `recall_stats` | 召回统计信息 | `{ "kb_id": "可选" }` | `total_vectors`、`total_shards`、`simd_support`、`shards[]` |

#### 🖼️ 图文混合（v2.0新增）

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `ingest_mixed` | 图片 + 文本同批次入库（图片校验压缩 → 文本分块嵌入 → 图片向量化 → 共享 `group_id` 一次性写入） | `{ "texts": ["..."], "text": "可选单条", "images": [{ "path": "本地路径" } 或 { "data_base64": "…", "name": "可选", "caption": "可选" }], "kb_id": "可选", "source": "可选", "category": "可选", "tags": [...], "chunk_size": "可选", "chunk_overlap": "可选", "group_id": "可选", "force": false }` | `success`、`error_code`、`kb_id`、`group_id`、`text_chunks`、`text_inserted`、`text_skipped`、`image_inserted`、`entries[]` |
| `recall_image` | 图片检索：只检索图片向量，返回相似图片 + 同组关联文本 | `path` 或 `data_base64`（二选一）、`name?`、`kb_id?`、`top_k?`、`threshold?`（默认 0）、`tags[]?`、`max_related_texts?`、`include_image_data?` | `success`、`error_code`、`kb_id`、`query_name`、`query_dim`、`embedder`、`total`、`results[{ id, shard_id, score, group_id, source, tags, image{ name, mime, width, height, bytes, caption, url, data_base64? }, texts[{ id, text, source, tags, chunk_index, total_chunks, timestamp }] }]` |
| `image_get` | 读取一张入库图片的二进制（从 C 库按偏移量读取） | `kb_id`、`entry_id` | `kb_id`、`entry_id`、`mime`、`bytes`、`data_base64`；不存在时返回 `IMAGE_NOT_FOUND` |

图片入库限制：宽或高超过 1920x1080、输入超过 32MB、无法解码的图片整批驳回（`IMAGE_TOO_LARGE` / `IMAGE_TOO_LARGE_BYTES` / `IMAGE_UNSUPPORTED`）；非 Windows 平台返回 `IMAGE_UNSUPPORTED_PLATFORM`。
其余错误码：`EMPTY_BATCH`、`KB_NOT_FOUND`、`IMAGE_EMPTY`、`IMAGE_PROCESS_FAILED`、`EMBEDDING_MISMATCH`、`EMBEDDING_FAILED`、`IMAGE_EMBED_FAILED`、`WRITE_FAILED`，以及请求层面的 `IMAGE_INVALID_BASE64`、`IMAGE_FILE_NOT_FOUND`、`IMAGE_SOURCE_MISSING`。
文本检索 `recall` 只查文本向量、图片检索 `recall_image` 只查图片向量；命中后按 `group_id` 回填另一侧，另一侧不存在时对应数组为空。

#### 🗂️ 知识库管理

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `kb_list` | 知识库列表 | 无 | `knowledge_bases[{id, name, description, created_at, updated_at, is_default, entry_count, shard_count, fts_docs, fts_terms, text_count, image_count}]` |
| `kb_create` | 创建知识库 | `{ "name": "...", "description": "可选", "kb_id": "可选" }` | `knowledge_base` |
| `kb_update` | 更新知识库 | `{ "kb_id": "...", "name": "可选", "description": "可选" }` | `message` |
| `kb_delete` | 删除知识库（`default` 不可删） | `{ "kb_id": "..." }` | `message` |
| `kb_status` | 知识库状态 | `{ "kb_id": "..." }` | 状态 |
| `list_kb_contents` | 分页浏览知识库条目 | `{ "kb_id": "...", "page": "可选", "page_size": "可选", "include_text": "可选" }` | `total`、`page`、`page_size`、`total_pages`、`entries[]`（条目含 `kind`、`group_id`、`image_name`、`image_mime`、`image_width`、`image_height`、`image_bytes`、`image_url`） |

#### 💾 数据库管理

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `db_status` | 数据库状态 | `{ "kb_id": "..." }`（`all` 表示聚合全部知识库） | `rag_path`、`total_shards`、`total_entries`、`fts_docs`、`fts_terms`、`disk_usage_mb`、`shards[]` |
| `db_index` | 主索引详情 | `{ "kb_id": "可选" }` | `kb_id`、`version`、`created_at`、`updated_at`、`total_shards`、`total_entries`、`shards` |
| `db_delete`（别名 `delete_entry`） | 软删除条目 | `{ "entry_id": "...", "kb_id": "可选", "shard_id": "可选" }`（实现只读 `entry_id`，缺则返回「缺少 entry_id 参数」） | `message` |
| `db_rebuild` | 从 A/B/C 库重建偏移索引 | `{ "kb_id": "可选", "shard_id": "可选" }` | `kb_id`、`shard_id`、`entry_count`、`updated_at` |
| `db_read` | 读取条目内容 | `{ "kb_id": "...", "shard_id": "...", "entry_id": "可选" }`（实现同时要求 `shard_id` 与 `entry_id`） | `entry_id`、`shard_id`、`vector_dimension`、`vector`、`text`、`text_length` |
| `vector_benchmark` | 向量检索性能基准测试 | 无 | 检索速度、SIMD 模式等 |

#### ⚙️ 配置管理

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `get_config` | 获取当前配置 | 无 | `model{…}`、`image{max_width, max_height, embedder, vector_dimension}`、`service{…}` |
| `get_env_descriptions` | 配置项说明（v2.0新增） | 无 | `env_descriptions[{key, path, group, label, desc, default, options?, type?}]` |
| `update_config` | 更新配置（部分更新） | `{ "key": "value", ... }` | 更新结果 |

#### 🧵 线程管理

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `thread_status` | 线程池状态 | 无 | 活跃线程数、队列深度 |
| `thread_tasks` | 当前任务列表 | 无 | 任务 ID、状态、进度 |
| `thread_cancel` | 取消指定任务 | `{ "task_id": "..." }` | 取消结果 |
| `thread_adjust` | 动态调整线程数 | `{ "max_threads": 8 }` | 调整结果 |

> `thread_*` 在 v2.0未改动，参数与返回结构见 `WS接口调用指南.md`（接口描述文档 §2.8 同样以该文档为准）。

#### 💿 Alist 备份

| Action | 说明 | data 参数 | 返回 |
|---|---|---|---|
| `backup_now` | 立即触发备份 | 无 | 备份结果 |
| `backup_list` | 查询备份列表 | 无 | 备份版本列表 |
| `backup_restore` | 回滚到指定版本 | `{ "version": "..." }` | 恢复结果 |
| `backup_cleanup` | 清理旧备份 | `{ "keep": 5 }` | 清理结果 |
| `backup_status` | 备份状态 | 无 | 上次备份时间、下次备份时间 |
| `backup_kb` | 备份指定知识库 | 见 `WS接口调用指南.md` | 备份结果 |
| `restore_kb` | 回滚指定知识库 | 见 `WS接口调用指南.md` | 回滚结果 |
| `list_kb_backups` | 查询知识库的备份版本 | 见 `WS接口调用指南.md` | 备份版本列表 |
| `backup_all` | 备份全部知识库 | 见 `WS接口调用指南.md` | 备份结果 |
| `create_backup_all` | 创建全量备份 | 见 `WS接口调用指南.md` | 备份结果 |
| `list_all_backups` | 查询全量备份列表 | 见 `WS接口调用指南.md` | 备份版本列表 |
| `restore_all` | 回滚全部知识库 | 见 `WS接口调用指南.md` | 回滚结果 |
| `alist_login` | Alist 登录 | 见 `WS接口调用指南.md` | 登录结果 |

> `backup_*`、`backup_kb`、`restore_kb`、`list_kb_backups`、`backup_all`、`create_backup_all`、`list_all_backups`、`restore_all`、`alist_login` 在 v2.0未改动，参数与返回结构见 `WS接口调用指南.md`。

#### 🌐 HTTP REST API

WebUI 使用的 HTTP 接口：

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/api/auth/status` | 认证状态（是否已设密码、是否已登录） |
| `POST` | `/api/auth/setup` | 首次设置密码 |
| `POST` | `/api/auth/login` | 登录 |
| `POST` | `/api/auth/logout` | 登出 |
| `POST` | `/api/auth/change-password` | 修改密码 |
| `GET` | `/api/config` | 获取配置 |
| `POST` | `/api/config` | 更新配置 |
| `GET` | `/api/status` | 系统状态 |

> **v2.0变更**：上表中的 `/api/auth/*` 五个接口属于已删除的密码登录设计，当前版本不再提供；
> `/api/config` 与 `/api/status` 保留，由 cat_rag 自带的 Web 服务提供。

当前版本（v2.0/ 独立发布版）实际提供的 HTTP 接口（默认地址 `http://127.0.0.1:3088/`）：

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/` | 喵~ c#_rag 管理页面（内嵌 `webui.html`，无密码登录） |
| `POST` | `/api/rag` | action 调用入口：请求体 `{ "action": "...", "request_id": "可选", "data": { } }`，响应 `{ "type": "response\|error", "action", "request_id", "message", "data" }`；本地模式进程内直连，远程模式转发到远程 RAG 库 |
| `GET` | `/api/status` | `{ status, server, version, mcp_endpoint, rag{ running, mode, description, web_url, api_url, data_root, default_kb, log_file } }` |
| `GET` | `/api/config` | `{ config: <get_config.data>, env_descriptions: [...] }` |
| `POST` | `/api/config` | 请求体同 `update_config` 的 data；返回 `{ success, message }` |
| `GET` | `/api/kb/list` | 同 `kb_list` 的 data |
| `GET` | `/api/docs` | 文档列表 `{ docs: [文件名…] }`（读取文档目录下的 `*.md`） |
| `GET` | `/api/docs?name=文件名` | `{ name, content }` |
| `GET` | `/api/rag/image?kb_id=&entry_id=` | 入库图片的二进制（`Cache-Control: max-age=3600`）；`recall` / `recall_image` 结果里的 `image.url` 就是这个相对路径 |
| `GET` | `/api/kb/{id}/export_text` | 导出知识库全部文本（`text/plain` 附件） |
| `GET` | `/api/kb/{id}/zip` | 下载整库 ZIP（含 `kb_manifest.json`） |
| `POST` | `/api/kb/{id}/zip[?force=1]` | 上传 ZIP 覆盖知识库；`default` 库禁止覆盖；来源库不一致返回 409 `KB_ID_MISMATCH` |
| `GET` | `/api/logs` | `{ lines: [最近 200 行], remote }` |
| `POST` | `/api/logs/clear` | 清空日志缓冲 |

安全约束：只接受本机 Origin（带非本机 Origin 的请求返回 403）；默认只监听回环地址；无密码登录，因此不要把监听地址改成对外地址。
接口清单与 `项目文档\RAG库接口描述.md` 保持一致（该文档为接口的权威描述）。

---

## 🚀 快速上手

### Linux 快速部署

```bash
# 直接运行
./rag_server

# 后台守护进程模式
./rag_server -d

# 重置密码
./rag_server --reset-password 新密码

# 清空密码（进入首次设置模式）
./rag_server --reset-password
```

### Windows 直接运行

```cmd
rag_server.exe

# 重置密码
rag_server.exe --reset-password 新密码

# 清空密码
rag_server.exe --reset-password
```

### 前置依赖

- **嵌入模型**：需要 Ollama 或阿里云百炼的嵌入服务
  - Ollama 示例：`ollama pull nomic-embed-text`
- **重排序模型**：需要 Ollama 或阿里云百炼的重排序服务
  - Ollama 示例：`ollama pull ms-marco-MiniLM-L-6-v2`
- **Alist**（可选）：如需网盘备份功能

### 首次启动

1. 启动服务后，浏览器访问 `http://<host>:<port>`
2. 首次访问会进入密码设置页面，设置一个至少 4 位的密码
3. 进入 WebUI 后在「配置」页面设置嵌入和重排序模型的 API 地址
4. 在「知识库」页面开始入库和查询

---

## 🔑 忘记密码怎么办？

> ⚠️ 本节为 v1 遗留内容，已废弃。当前版本（v2.0/ 独立发布版）已删除密码登录设计：
> 页面与接口都不需要登录，本节涉及的「重置密码」「清空密码」命令（`--reset-password`）与 `webui.password_hash` 配置项均已移除，不再适用。
> 以下原文仅作为历史说明保留。

### 方法一：命令行重置（推荐）

```bash
# 设置新密码（至少4位）
rag_server --reset-password 你的新密码

# 清空密码（下次访问进入首次设置模式）
rag_server --reset-password
```

### 方法二：手动编辑配置文件

打开 `config.json`，将 `webui.password_hash` 改为空字符串 `""`：

```json
"webui": {
    "enabled": true,
    "password_hash": ""
}
```

保存后重启服务，即可重新设置密码。

---

~嗯，项目文档到此就结束了（项目 qwen3.7max 小 100 token 的费用....有点贵啊），有用的话就点个 star 吧~ ⭐

**项目作者**：烧年糕 + AIGC 助手

