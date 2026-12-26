# RAG 库 WebSocket API 调用指南

> 基于项目 `c:\Users\九\source\repos\rag库\rag库` 的 `Program.cs` 与 `RagSystem.Ws.cs` 生成。
> 仅包含调用方需要关注的信息，不包含内部实现细节。

---

## 1. 连接与消息协议

### 1.1 连接信息
- **默认监听地址**：`0.0.0.0`（可通过环境变量 `RAG_WS_IP` 覆盖）
- **默认端口**：`8888`（可通过环境变量 `RAG_WS_PORT` 覆盖）
- **路径**：`/`，标准 WebSocket 握手升级
- **Action 大小写不敏感**

### 1.2 客户端 → 服务端请求格式
```json
{
  "action": "操作名称",
  "request_id": "可选的追踪ID",
  "data": { ... }
}
```

### 1.3 服务端 → 客户端响应格式
```json
{
  "type": "response|error|progress|broadcast",
  "action": "操作名称",
  "request_id": "回显请求中的 request_id",
  "message": "可读描述",
  "data": { ... }
}
```

- `response`：请求成功
- `error`：请求失败
- `progress`：长耗时操作中的进度推送（非最终响应）
- `broadcast`：服务器主动广播

### 1.4 知识库 ID 校验

所有需要 `kb_id` 的接口都会先校验知识库是否存在。如果传入的 `kb_id` 未通过 `kb_create` 创建，服务端会返回错误，**不会**再自动创建幽灵目录：

```json
{
  "type": "error",
  "action": "recall",
  "request_id": "rc-001",
  "message": "知识库不存在: some_ghost_id"
}
```

---

## 2. Action 总览

| 分组 | Action |
|------|--------|
| 配置管理 | `get_config`, `update_config` |
| 嵌入/重排序 | `test_embedding`, `embedding`, `embedding_batch`, `test_rerank`, `rerank` |
| 数据入库 | `ingest`, `ingest_batch`, `ingest_single` |
| 检索 | `recall`, `keyword_search`, `recall_direct`, `recall_stats` |
| 数据库状态/管理 | `db_status`, `db_index`, `db_read`, `db_delete`, `db_rebuild`, `vector_benchmark` |
| 知识库管理 | `kb_list`, `kb_create`, `kb_update`, `kb_delete`, `kb_status` |
| 备份/回滚 | `backup_now`, `backup_list`, `backup_restore`, `backup_cleanup`, `backup_status`, `backup_kb`, `restore_kb`, `list_kb_backups`, `backup_all`, `create_backup_all`, `list_all_backups`, `restore_all` |
| 线程管理 | `thread_status`, `thread_tasks`, `thread_cancel`, `thread_adjust` |
| 文件/非结构化处理 | `file_parse`, `file_audit`, `file_ingest`, `file_ingest_batch` |
| 其他 | `ping`, `status`, `list_actions` |

---

## 3. 配置管理

### `get_config`
**功能描述**：获取当前完整的服务配置（模型配置 + 服务配置）。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `model` | object | 模型配置 |
| `model.embedding_provider` | string | 嵌入服务提供方，如 `ollama` / `bailian` |
| `model.embedding_api_url` | string | 嵌入 API 地址 |
| `model.embedding_api_key` | string | 嵌入 API 密钥 |
| `model.embedding_model_name` | string | 嵌入模型名 |
| `model.rerank_provider` | string | 重排序服务提供方 |
| `model.rerank_api_url` | string | 重排序 API 地址 |
| `model.rerank_api_key` | string | 重排序 API 密钥 |
| `model.rerank_model_name` | string | 重排序模型名 |
| `service` | object | 服务配置 |
| `service.ws_ip` | string | WebSocket 监听 IP |
| `service.ws_port` | int | WebSocket 端口 |
| `service.backup_interval_hours` | int | 本地备份周期（小时） |
| `service.vector_db_shard_threshold` | int | 向量库分片阈值（条目数） |
| `service.recall_top_k` | int | 默认召回条数 |
| `service.recall_temperature` | double | 召回温度值 |
| `service.recall_similarity_threshold` | double | 召回相似度阈值 |
| `service.chunk_size` | int | 文本分块大小 |
| `service.chunk_overlap` | int | 分块重叠长度 |

**请求示例**
```json
{
  "action": "get_config",
  "request_id": "cfg-001"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "get_config",
  "request_id": "cfg-001",
  "message": "获取配置成功",
  "data": {
    "model": {
      "embedding_provider": "ollama",
      "embedding_api_url": "http://127.0.0.1:11434/api/embeddings",
      "embedding_api_key": "",
      "embedding_model_name": "nomic-embed-text",
      "rerank_provider": "ollama",
      "rerank_api_url": "http://127.0.0.1:11434/api/rerank",
      "rerank_api_key": "",
      "rerank_model_name": "ms-marco-MiniLM-L-6-v2"
    },
    "service": {
      "ws_ip": "0.0.0.0",
      "ws_port": 8888,
      "backup_interval_hours": 24,
      "vector_db_shard_threshold": 100000,
      "recall_top_k": 5,
      "recall_temperature": 0.7,
      "recall_similarity_threshold": 0.5,
      "chunk_size": 500,
      "chunk_overlap": 50
    }
  }
}
```

---

### `update_config`
**功能描述**：部分更新配置并保存到 `config.json`。只覆盖请求中出现的字段，支持 `model.*` 与 `service.*` 下的所有字段。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `model` | object | 否 | - | 要更新的模型配置 |
| `service` | object | 否 | - | 要更新的服务配置 |

**响应数据字段**：无（仅通过 `message` 返回更新结果）

**请求示例**
```json
{
  "action": "update_config",
  "request_id": "cfg-002",
  "data": {
    "model": {
      "embedding_model_name": "nomic-embed-text-v2"
    },
    "service": {
      "recall_top_k": 10,
      "recall_similarity_threshold": 0.6
    }
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "update_config",
  "request_id": "cfg-002",
  "message": "配置更新成功，共更新 3 个字段"
}
```

---

## 4. 嵌入/重排序

### `test_embedding`
**功能描述**：测试嵌入服务是否可正常连接。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `provider` | string | 提供方 |
| `api_url` | string | 实际请求的 API 地址 |
| `model_name` | string | 模型名 |
| `vector_dimension` | int | 向量维度 |

**请求示例**
```json
{
  "action": "test_embedding",
  "request_id": "emb-001"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "test_embedding",
  "request_id": "emb-001",
  "message": "嵌入服务连接成功",
  "data": {
    "success": true,
    "provider": "ollama",
    "api_url": "http://127.0.0.1:11434/api/embeddings",
    "model_name": "nomic-embed-text",
    "vector_dimension": 768
  }
}
```

---

### `embedding`
**功能描述**：对单段文本生成向量。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `text` | string | 是 | - | 待编码文本 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `text_length` | int | 输入文本长度 |
| `vector_dimension` | int | 向量维度 |
| `vector` | array[float] | 生成的浮点向量 |

**请求示例**
```json
{
  "action": "embedding",
  "request_id": "emb-002",
  "data": {
    "text": "RAG 系统用于检索增强生成"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "embedding",
  "request_id": "emb-002",
  "message": "向量生成成功，维度: 768",
  "data": {
    "text_length": 15,
    "vector_dimension": 768,
    "vector": [0.0123, -0.0456, 0.0789]
  }
}
```

---

### `embedding_batch`
**功能描述**：批量生成文本向量。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `texts` | array[string] | 是 | - | 文本数组 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `count` | int | 返回向量数量 |
| `vector_dimension` | int | 向量维度 |
| `vectors` | array[array[float]] | 向量列表 |

**请求示例**
```json
{
  "action": "embedding_batch",
  "request_id": "emb-003",
  "data": {
    "texts": ["第一条文本", "第二条文本"]
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "embedding_batch",
  "request_id": "emb-003",
  "message": "批量向量生成成功，共 2 个",
  "data": {
    "count": 2,
    "vector_dimension": 768,
    "vectors": [
      [0.0123, -0.0456],
      [0.0987, 0.0654]
    ]
  }
}
```

---

### `test_rerank`
**功能描述**：测试重排序服务是否可正常连接。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `provider` | string | 提供方 |
| `api_url` | string | API 地址 |
| `model_name` | string | 模型名 |
| `result_count` | int | 测试返回结果数 |

**请求示例**
```json
{
  "action": "test_rerank",
  "request_id": "rr-001"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "test_rerank",
  "request_id": "rr-001",
  "message": "重排序服务连接成功",
  "data": {
    "success": true,
    "provider": "ollama",
    "api_url": "http://127.0.0.1:11434/api/rerank",
    "model_name": "ms-marco-MiniLM-L-6-v2",
    "result_count": 3
  }
}
```

---

### `rerank`
**功能描述**：对候选文档按查询相关性重排序。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `query` | string | 是 | - | 查询文本 |
| `documents` | array[string] | 是 | - | 候选文档列表 |
| `top_k` | int | 否 | `5` | 返回前 K 条 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `query` | string | 查询文本 |
| `document_count` | int | 输入文档数 |
| `result_count` | int | 返回结果数 |
| `results` | array[object] | 排序后的结果 |
| `results[].index` | int | 原文档索引 |
| `results[].document` | string | 文档内容 |
| `results[].score` | float | 重排序分数 |

**请求示例**
```json
{
  "action": "rerank",
  "request_id": "rr-002",
  "data": {
    "query": "什么是 RAG",
    "documents": ["RAG 是检索增强生成。", "这是一种新型数据库。"],
    "top_k": 3
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "rerank",
  "request_id": "rr-002",
  "message": "重排序完成，返回 2 条结果",
  "data": {
    "query": "什么是 RAG",
    "document_count": 2,
    "result_count": 2,
    "results": [
      {
        "index": 0,
        "document": "RAG 是检索增强生成。",
        "score": 0.9876
      },
      {
        "index": 1,
        "document": "这是一种新型数据库。",
        "score": 0.1234
      }
    ]
  }
}
```

---

## 5. 数据入库

### `ingest`
**功能描述**：单条长文本入库，服务端会自动按配置的分块大小切分并生成向量。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `text` | string | 是 | - | 待入库文本 |
| `source` | string | 否 | `"direct"` | 来源标识 |
| `kb_id` | string | 否 | `"default"` | 目标知识库 ID |
| `tags` | array[string] | 否 | `null` | 标签列表 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `kb_id` | string | 知识库 ID |
| `inserted` | int | 实际插入条目数 |
| `skipped` | int | 跳过条目数 |
| `total_chunks` | int | 总块数 |
| `source` | string | 来源 |
| `tags` | array[string] | 标签 |
| `entries` | array[object] | 插入的条目信息 |
| `entries[].id` | string | 条目 UUID |
| `entries[].shard` | string | 所属分片 ID |
| `entries[].hash` | string | 内容哈希 |
| `entries[].vector_dim` | int | 向量维度 |
| `entries[].text_length` | int | 文本长度 |
| `entries[].chunk_index` | int | 块序号 |
| `entries[].total_chunks` | int | 总块数 |

**请求示例**
```json
{
  "action": "ingest",
  "request_id": "in-001",
  "data": {
    "text": "RAG 系统结合了检索与生成模型。它先从知识库中召回相关文档，再由大模型生成答案。",
    "source": "manual",
    "kb_id": "default",
    "tags": ["intro", "rag"]
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "ingest",
  "request_id": "in-001",
  "message": "入库成功",
  "data": {
    "success": true,
    "kb_id": "default",
    "inserted": 2,
    "skipped": 0,
    "total_chunks": 2,
    "source": "manual",
    "tags": ["intro", "rag"],
    "entries": [
      {
        "id": "a1b2c3d4",
        "shard": "shard_001",
        "hash": "e3b0c442...",
        "vector_dim": 768,
        "text_length": 32,
        "chunk_index": 0,
        "total_chunks": 2
      }
    ]
  }
}
```

---

### `ingest_batch`
**功能描述**：批量独立文本入库（每条文本作为一个独立条目，不会自动分块）。当前实现固定写入默认知识库，暂不支持 `kb_id` 与 `tags` 参数。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `texts` | array[string] | 是 | - | 文本数组 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `inserted` | int | 插入数 |
| `skipped` | int | 跳过数 |
| `entries` | array[object] | 同 `ingest` 的 `entries`，不含 `chunk_index` / `total_chunks` |

**请求示例**
```json
{
  "action": "ingest_batch",
  "request_id": "in-002",
  "data": {
    "texts": ["短文本 A", "短文本 B", "短文本 C"]
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "ingest_batch",
  "request_id": "in-002",
  "message": "批量入库成功",
  "data": {
    "success": true,
    "inserted": 3,
    "skipped": 0,
    "entries": [
      {
        "id": "id-001",
        "shard": "shard_001",
        "hash": "hash-001",
        "vector_dim": 768,
        "text_length": 6
      }
    ]
  }
}
```

---

### `ingest_single`
**功能描述**：单条文本直接入库，不做分块。当前实现固定写入默认知识库，暂不支持 `kb_id` 与 `tags` 参数。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `text` | string | 是 | - | 待入库文本 |

**响应数据字段**：同 `ingest_batch`

**请求示例**
```json
{
  "action": "ingest_single",
  "request_id": "in-003",
  "data": {
    "text": "这是一段不需要分块的短文本"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "ingest_single",
  "request_id": "in-003",
  "message": "入库成功",
  "data": {
    "success": true,
    "kb_id": "default",
    "inserted": 1,
    "skipped": 0,
    "entries": [
      {
        "id": "id-002",
        "shard": "shard_001",
        "hash": "hash-002",
        "vector_dim": 768,
        "text_length": 16
      }
    ]
  }
}
```

---

## 6. 检索

### `recall`
**功能描述**：完整召回流程：查询向量化 → 向量检索 → 可选重排序 → 返回结果。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `query` | string | 是 | - | 查询文本 |
| `kb_id` | string | 否 | `"default"` | 目标知识库 ID |
| `top_k` | int | 否 | `Config.Service.RecallTopK` | 返回前 K 条 |
| `threshold` | float | 否 | `Config.Service.RecallSimilarityThreshold` | 相似度阈值 |
| `rerank` | bool | 否 | `true` | 是否启用重排序 |
| `use_cache` | bool | 否 | `true` | 是否使用缓存 |
| `deep_search` | bool | 否 | `false` | 深度查询（强制跳过缓存） |
| `tags` | array[string] | 否 | `null` | 按标签筛选 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `query` | string | 查询文本 |
| `kb_id` | string | 知识库 ID |
| `results` | array[object] | 召回结果 |
| `total` | int | 结果数量 |
| `elapsed_ms` | float | 耗时（毫秒） |
| `embedding_dim` | int | 查询向量维度 |
| `reranked` | bool | 是否经过重排序 |

`results` 中每条字段：
- `id`, `text`, `shard_id`, `text_length`
- `vector_score`（rerank=true 时）/ `score`（rerank=false 时）
- `rerank_score`（rerank=true 时）
- `source`, `category`, `tags`, `chunk_index`, `total_chunks`, `timestamp`

**请求示例**
```json
{
  "action": "recall",
  "request_id": "rc-001",
  "data": {
    "query": "RAG 的工作流程",
    "kb_id": "default",
    "top_k": 5,
    "threshold": 0.5,
    "rerank": true,
    "use_cache": true,
    "deep_search": false,
    "tags": ["intro"]
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "recall",
  "request_id": "rc-001",
  "message": "召回完成: 2 条结果, 耗时 320ms",
  "data": {
    "query": "RAG 的工作流程",
    "kb_id": "default",
    "results": [
      {
        "id": "id-100",
        "text": "RAG 先从知识库召回相关文档...",
        "vector_score": 0.9123,
        "rerank_score": 0.9456,
        "shard_id": "shard_001",
        "text_length": 120,
        "source": "manual",
        "category": "",
        "tags": ["intro"],
        "chunk_index": 0,
        "total_chunks": 2,
        "timestamp": "2026-07-04T10:00:00"
      }
    ],
    "total": 2,
    "elapsed_ms": 320.5,
    "embedding_dim": 768,
    "reranked": true
  }
}
```

---

### `keyword_search`
**功能描述**：关键词查询模式。从聊天式输入中自动提取关键词（去除语气词/疑问词/代词等停用词），然后用 FTS 倒排索引逐词检索，合并去重后按命中数和 FTS 分数排序。可选用重排序精排。不需要走向量嵌入。

**与 `recall` 的区别**：
- `recall` 走向量语义检索（需要 embedding），适合长句语义相似度匹配
- `keyword_search` 走 FTS 关键词检索（不需要 embedding），适合短词精确匹配和聊天式输入

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `query` | string | 是 | - | 查询文本（聊天式输入，自动提取关键词） |
| `kb_id` | string | 否 | `default` | 目标知识库 ID |
| `top_k` | int | 否 | 配置值 | 返回条数 |
| `min_score` | double | 否 | `0.0` | 最低 FTS 累计分数阈值 |
| `rerank` | bool | 否 | `false` | 是否对候选结果做重排序精排 |
| `extract_only` | bool | 否 | `false` | 仅提取关键词不检索（用于调试关键词提取效果） |

**关键词提取规则**：
- 去除中文停用词（疑问词、语气词、代词、量词、连词等）
- 去除英文停用词（the, is, what, know, tell 等）
- 识别引号内的强调内容（高权重）
- 按"的/是/有/和/与"切分中文短语
- 去除首尾停用词保留核心
- 英文单词保留原文大小写，长度 ≥2
- 最终去重保序，最多 10 个关键词

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `query` | string | 原始查询文本 |
| `kb_id` | string | 查询的知识库 ID |
| `keywords` | string[] | 提取到的关键词列表 |
| `results` | array | 检索结果数组 |
| `results[].id` | string | 条目 UUID |
| `results[].text` | string | 文本内容 |
| `results[].score` | double | FTS 累计分数（未重排序时） |
| `results[].fts_score` | double | FTS 累计分数（重排序时） |
| `results[].rerank_score` | double | 重排序分数（重排序时） |
| `results[].matched_keywords` | string[] | 命中的关键词列表 |
| `results[].keyword_count` | int | 命中关键词数量 |
| `results[].shard_id` | string | 分片 ID |
| `results[].text_length` | int | 文本长度 |
| `total` | int | 结果总数 |
| `elapsed_ms` | double | 总耗时（毫秒） |
| `reranked` | bool | 是否做了重排序 |

**请求示例（关键词检索）**
```json
{
  "action": "keyword_search",
  "request_id": "kw-001",
  "data": {
    "query": "你知道RAG架构怎么实现的吗？",
    "kb_id": "default",
    "top_k": 5,
    "rerank": false
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "keyword_search",
  "request_id": "kw-001",
  "message": "关键词查询完成: 3 条结果, 耗时 45ms",
  "data": {
    "query": "你知道RAG架构怎么实现的吗？",
    "kb_id": "default",
    "keywords": ["RAG", "架构", "实现"],
    "results": [
      {
        "id": "a1b2c3d4-...",
        "text": "RAG架构通过向量检索+大语言模型生成回答...",
        "score": 2.85,
        "matched_keywords": ["RAG", "架构", "实现"],
        "keyword_count": 3,
        "shard_id": "shard_20260704_...",
        "text_length": 256
      }
    ],
    "total": 3,
    "elapsed_ms": 45.2,
    "reranked": false
  }
}
```

**请求示例（仅提取关键词）**
```json
{
  "action": "keyword_search",
  "request_id": "kw-002",
  "data": {
    "query": "他xzx就是个xxx",
    "extract_only": true
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "keyword_search",
  "request_id": "kw-002",
  "message": "提取到 2 个关键词",
  "data": {
    "query": "他xzx就是个xxx",
    "keywords": ["xzx", "xxx"],
    "elapsed_ms": 0.5
  }
}
```

**错误处理**

| 错误消息 | 原因 |
|----------|------|
| `缺少 query 参数` | 未提供查询文本 |
| `知识库不存在: xxx` | `kb_id` 未通过 `kb_create` 创建 |

---

### `recall_direct`
**功能描述**：直接对指定分片做向量检索，主要用于调试。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `shard_id` | string | 是 | - | 分片 ID |
| `kb_id` | string | 否 | `"default"` | 知识库 ID |
| `top_k` | int | 否 | `5` | 返回前 K 条 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 知识库 ID |
| `query_id` | string | 用作查询向量的候选条目 ID |
| `shard_id` | string | 分片 ID |
| `total_candidates` | int | 候选总数 |
| `results` | array[object] | 检索结果 |
| `results[].id` | string | 条目 ID |
| `results[].score` | float | 相似度分数 |
| `results[].text` | string | 文本内容 |
| `results[].text_length` | int | 文本长度 |
| `elapsed_ms` | float | 耗时 |

**请求示例**
```json
{
  "action": "recall_direct",
  "request_id": "rc-002",
  "data": {
    "shard_id": "shard_001",
    "kb_id": "default",
    "top_k": 5
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "recall_direct",
  "request_id": "rc-002",
  "message": "直接检索完成: 3 条, 耗时 12.34ms",
  "data": {
    "kb_id": "default",
    "query_id": "id-001",
    "shard_id": "shard_001",
    "total_candidates": 100,
    "results": [
      {
        "id": "id-001",
        "score": 1.0,
        "text": "RAG 先从知识库召回相关文档...",
        "text_length": 120
      }
    ],
    "elapsed_ms": 12.34
  }
}
```

---

### `recall_stats`
**功能描述**：获取指定知识库的召回模块统计信息。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | `default` | 目标知识库 ID |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 查询的知识库 ID |
| `total_vectors` | int | 向量总数 |
| `total_shards` | int | 分片总数 |
| `simd_support` | string | SIMD 模式：`AVX2` / `SSE` / `Scalar` |
| `recall_config` | object | 当前召回配置 |
| `recall_config.top_k` | int | 默认召回条数 |
| `recall_config.threshold` | double | 相似度阈值 |
| `recall_config.temperature` | double | 温度值 |
| `shards` | array[object] | 各分片统计 |
| `shards[].shard_id` | string | 分片 ID |
| `shards[].vector_count` | int | 向量数 |
| `shards[].vector_dim` | int | 向量维度 |
| `shards[].vector_data_mb` | float | 向量数据占用内存（MB） |
| `shards[].simd_mode` | string | 该分片搜索使用的 SIMD 模式 |

**请求示例**
```json
{
  "action": "recall_stats",
  "request_id": "rc-003",
  "data": { "kb_id": "default" }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "recall_stats",
  "request_id": "rc-003",
  "message": "统计: 1500 个向量, 3 个分片",
  "data": {
    "kb_id": "default",
    "total_vectors": 1500,
    "total_shards": 3,
    "simd_support": "AVX2",
    "recall_config": {
      "top_k": 5,
      "threshold": 0.5,
      "temperature": 0.7
    },
    "shards": [
      {
        "shard_id": "shard_001",
        "vector_count": 800,
        "vector_dim": 768,
        "vector_data_mb": 2.34,
        "simd_mode": "AVX2"
      }
    ]
  }
}
```

---

## 7. 数据库状态/管理

### `db_status`
**功能描述**：获取指定知识库的数据库状态。支持 `kb_id="all"` 聚合所有知识库。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | `"default"` | 知识库 ID，传 `"all"` 聚合全部 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 知识库 ID 或 `"all"` |
| `rag_path` | string | 数据根路径 |
| `total_shards` | int | 总分片数 |
| `total_entries` | int | 总条目数 |
| `fts_docs` | int | 全文索引文档数 |
| `fts_terms` | int | 全文索引词项数 |
| `disk_usage_bytes` | long | 磁盘占用字节 |
| `disk_usage_mb` | float | 磁盘占用 MB |
| `shards` | array[object] | 分片列表 |
| `shards[].id` | string | 分片 ID |
| `shards[].kb_id` | string | 所属知识库 ID |
| `shards[].kb_name` | string | 知识库名称 |
| `shards[].entry_count` | int | 条目数 |
| `shards[].deleted_count` | int | 已软删除数 |
| `shards[].is_readonly` | bool | 是否只读 |
| `shards[].created_at` | string | 创建时间 |
| `shards[].updated_at` | string | 更新时间 |

**请求示例**
```json
{
  "action": "db_status",
  "request_id": "db-001",
  "data": {
    "kb_id": "all"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "db_status",
  "request_id": "db-001",
  "message": "数据库状态: 2 个分片, 1200 条数据",
  "data": {
    "kb_id": "all",
    "rag_path": "rag",
    "total_shards": 2,
    "total_entries": 1200,
    "fts_docs": 1200,
    "fts_terms": 8500,
    "disk_usage_bytes": 5242880,
    "disk_usage_mb": 5.0,
    "shards": [
      {
        "id": "shard_001",
        "kb_id": "default",
        "kb_name": "默认知识库",
        "entry_count": 1000,
        "deleted_count": 10,
        "is_readonly": false,
        "created_at": "2026-07-01 10:00:00",
        "updated_at": "2026-07-04 10:00:00"
      }
    ]
  }
}
```

---

### `db_index`
**功能描述**：获取指定知识库的主索引详情。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | `"default"` | 知识库 ID |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 知识库 ID |
| `version` | int | 索引版本 |
| `created_at` | string | 创建时间 |
| `updated_at` | string | 更新时间 |
| `total_shards` | int | 总分片数 |
| `total_entries` | int | 总条目数 |
| `shards` | array | 分片元数据数组 |

**请求示例**
```json
{
  "action": "db_index",
  "request_id": "db-002",
  "data": {
    "kb_id": "default"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "db_index",
  "request_id": "db-002",
  "message": "主索引获取成功",
  "data": {
    "kb_id": "default",
    "version": 3,
    "created_at": "2026-07-01 10:00:00",
    "updated_at": "2026-07-04 10:00:00",
    "total_shards": 2,
    "total_entries": 1200,
    "shards": []
  }
}
```

---

### `db_read`
**功能描述**：按分片 ID 与条目 ID 读取单条原始向量与文本。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `shard_id` | string | 是 | - | 分片 ID |
| `entry_id` | string | 是 | - | 条目 UUID |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `entry_id` | string | 条目 ID |
| `shard_id` | string | 分片 ID |
| `vector_dimension` | int | 向量维度 |
| `vector` | array[float] | 向量数据 |
| `text` | string | 原始文本 |
| `text_length` | int | 文本长度 |

**请求示例**
```json
{
  "action": "db_read",
  "request_id": "db-003",
  "data": {
    "shard_id": "shard_001",
    "entry_id": "id-100"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "db_read",
  "request_id": "db-003",
  "message": "读取成功",
  "data": {
    "entry_id": "id-100",
    "shard_id": "shard_001",
    "vector_dimension": 768,
    "vector": [0.0123, -0.0456],
    "text": "RAG 先从知识库召回相关文档...",
    "text_length": 120
  }
}
```

---

### `db_delete`
**功能描述**：软删除指定分片中的条目。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `shard_id` | string | 是 | - | 分片 ID |
| `entry_id` | string | 是 | - | 条目 UUID |
| `kb_id` | string | 否 | `"default"` | 知识库 ID |

**响应数据字段**：无

**请求示例**
```json
{
  "action": "db_delete",
  "request_id": "db-004",
  "data": {
    "shard_id": "shard_001",
    "entry_id": "id-100",
    "kb_id": "default"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "db_delete",
  "request_id": "db-004",
  "message": "已标记软删除"
}
```

---

### `db_rebuild`
**功能描述**：重建分片索引。若 `shard_id` 为空或省略，则重建该知识库全部分片。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `shard_id` | string | 否 | `""` | 分片 ID |
| `kb_id` | string | 否 | `"default"` | 知识库 ID |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 知识库 ID |
| `shard_id` | string | 分片 ID |
| `entry_count` | int | 重建后条目数 |
| `updated_at` | string | 更新时间 |

**请求示例**
```json
{
  "action": "db_rebuild",
  "request_id": "db-005",
  "data": {
    "shard_id": "shard_001",
    "kb_id": "default"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "db_rebuild",
  "request_id": "db-005",
  "message": "分片 shard_001 索引重建完成: 990 条",
  "data": {
    "kb_id": "default",
    "shard_id": "shard_001",
    "entry_count": 990,
    "updated_at": "2026-07-04 10:05:00"
  }
}
```

---

### `vector_benchmark`
**功能描述**：向量计算性能基准测试，返回 QPS 与 Top-K 搜索耗时。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `dimension` | int | 否 | `768` | 向量维度 |
| `count` | int | 否 | `1000` | 候选向量数 |
| `iterations` | int | 否 | `100` | 迭代次数 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `simd_mode` | string | SIMD 模式：`AVX2` / `SSE` / `Scalar` |
| `dimension` | int | 测试维度 |
| `candidate_count` | int | 候选数 |
| `iterations` | int | 迭代次数 |
| `comparisons_per_second` | double | 每秒比较次数 |
| `search_top5_ms` | double | Top-5 搜索耗时（毫秒） |
| `top_results` | array[object] | Top-5 结果示例 |
| `top_results[].id` | string | 候选 ID |
| `top_results[].score` | float | 分数 |

**请求示例**
```json
{
  "action": "vector_benchmark",
  "request_id": "db-006",
  "data": {
    "dimension": 768,
    "count": 1000,
    "iterations": 100
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "vector_benchmark",
  "request_id": "db-006",
  "message": "基准测试完成: SIMD=AVX2, QPS=125000",
  "data": {
    "simd_mode": "AVX2",
    "dimension": 768,
    "candidate_count": 1000,
    "iterations": 100,
    "comparisons_per_second": 125000,
    "search_top5_ms": 0.85,
    "top_results": [
      {
        "id": "bench_42",
        "score": 0.9234
      }
    ]
  }
}
```

---

## 8. 知识库管理

### `kb_list`
**功能描述**：列出所有知识库及其统计信息。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `knowledge_bases` | array[object] | 知识库列表 |
| `knowledge_bases[].id` | string | 知识库 ID |
| `knowledge_bases[].name` | string | 名称 |
| `knowledge_bases[].description` | string | 描述 |
| `knowledge_bases[].created_at` | string | 创建时间 |
| `knowledge_bases[].updated_at` | string | 更新时间 |
| `knowledge_bases[].is_default` | bool | 是否为默认知识库 |
| `knowledge_bases[].entry_count` | int | 条目数 |
| `knowledge_bases[].shard_count` | int | 分片数 |
| `knowledge_bases[].fts_docs` | int | 全文索引文档数 |
| `knowledge_bases[].fts_terms` | int | 全文索引词项数 |

**请求示例**
```json
{
  "action": "kb_list",
  "request_id": "kb-001"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "kb_list",
  "request_id": "kb-001",
  "message": "共 2 个知识库",
  "data": {
    "knowledge_bases": [
      {
        "id": "default",
        "name": "默认知识库",
        "description": "系统默认知识库",
        "created_at": "2026-07-01 10:00:00",
        "updated_at": "2026-07-04 10:00:00",
        "is_default": true,
        "entry_count": 1200,
        "shard_count": 2,
        "fts_docs": 1200,
        "fts_terms": 8500
      }
    ]
  }
}
```

---

### `kb_create`
**功能描述**：创建新知识库。`kb_id` 与 `name` 分离：`kb_id` 用于目录名和后续查询，`name` 仅做显示。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | 由 `name` 生成 | 知识库唯一 ID，同时作为 `rag/kbs/{kb_id}/` 目录名 |
| `name` | string | 是 | - | 知识库显示名称 |
| `description` | string | 否 | `""` | 描述 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `knowledge_base` | object | 新创建的知识库信息 |
| `knowledge_base.id` | string | 实际使用的 ID（传入的 `kb_id` 清洗后，或从 `name` 生成） |
| `knowledge_base.name` | string | 显示名称 |
| `knowledge_base.description` | string | 描述 |
| `knowledge_base.created_at` | string | 创建时间 |
| `knowledge_base.updated_at` | string | 更新时间 |
| `knowledge_base.is_default` | bool | 是否默认 |

**请求示例**
```json
{
  "action": "kb_create",
  "request_id": "kb-002",
  "data": {
    "kb_id": "long_memory",
    "name": "长记忆保存库",
    "description": "存放需要长期保留的记忆片段"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "kb_create",
  "request_id": "kb-002",
  "message": "知识库创建成功",
  "data": {
    "knowledge_base": {
      "id": "long_memory",
      "name": "长记忆保存库",
      "description": "存放需要长期保留的记忆片段",
      "created_at": "2026-07-04 10:00:00",
      "updated_at": "2026-07-04 10:00:00",
      "is_default": false
    }
  }
}
```

---

### `kb_update`
**功能描述**：更新知识库名称或描述。默认知识库不可更新。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 是 | - | 知识库 ID |
| `name` | string | 否 | `null` | 新名称，不传则不更新 |
| `description` | string | 否 | `null` | 新描述，不传则不更新 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `knowledge_base` | object | 更新后的知识库信息 |

**请求示例**
```json
{
  "action": "kb_update",
  "request_id": "kb-003",
  "data": {
    "kb_id": "kb_abc123",
    "name": "产品文档库（新）",
    "description": "更新后的描述"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "kb_update",
  "request_id": "kb-003",
  "message": "更新成功",
  "data": {
    "knowledge_base": {
      "id": "kb_abc123",
      "name": "产品文档库（新）",
      "description": "更新后的描述",
      "created_at": "2026-07-04 10:00:00",
      "updated_at": "2026-07-04 10:05:00",
      "is_default": false
    }
  }
}
```

---

### `kb_delete`
**功能描述**：删除指定知识库。默认知识库不可删除。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 是 | - | 知识库 ID |

**响应数据字段**：无

**请求示例**
```json
{
  "action": "kb_delete",
  "request_id": "kb-004",
  "data": {
    "kb_id": "kb_abc123"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "kb_delete",
  "request_id": "kb-004",
  "message": "删除成功"
}
```

---

### `kb_status`
**功能描述**：获取单个知识库的状态统计。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | `"default"` | 知识库 ID |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 知识库 ID |
| `shard_count` | int | 分片数 |
| `total_entries` | int | 总条目数 |
| `deleted_entries` | int | 已软删除条目数 |
| `fts_docs` | int | 全文索引文档数 |
| `fts_terms` | int | 全文索引词项数 |
| `created_at` | string | 创建时间 |
| `updated_at` | string | 更新时间 |

**请求示例**
```json
{
  "action": "kb_status",
  "request_id": "kb-005",
  "data": {
    "kb_id": "default"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "kb_status",
  "request_id": "kb-005",
  "message": "知识库状态",
  "data": {
    "kb_id": "default",
    "shard_count": 2,
    "total_entries": 1200,
    "deleted_entries": 10,
    "fts_docs": 1200,
    "fts_terms": 8500,
    "created_at": "2026-07-01 10:00:00",
    "updated_at": "2026-07-04 10:00:00"
  }
}
```

---

## 9. 备份/回滚

### `backup_now`
**功能描述**：立即执行一次 Alist 增量备份（可通过 `force_full` 强制全量）。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `force_full` | bool | 否 | `false` | 是否强制全量备份 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `total_shards` | int | 总分片数 |
| `changed_shards` | int | 变化分片数 |
| `zip_hash` | string | 备份包哈希 |
| `zip_size` | long | 备份包大小（字节） |
| `remote_path` | string | Alist 远程路径 |

**请求示例**
```json
{
  "action": "backup_now",
  "request_id": "bk-001",
  "data": {
    "force_full": false
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_now",
  "request_id": "bk-001",
  "message": "备份成功",
  "data": {
    "success": true,
    "total_shards": 2,
    "changed_shards": 1,
    "zip_hash": "a1b2c3d4",
    "zip_size": 1048576,
    "remote_path": "/rag_backup/rag_backup_20260704_100000.zip"
  }
}
```

---

### `backup_list`
**功能描述**：列出所有 Alist 备份包。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `total` | int | 备份总数 |
| `backups` | array[object] | 备份列表 |
| `backups[].file_name` | string | 文件名 |
| `backups[].remote_path` | string | 远程路径 |
| `backups[].size` | long | 大小（字节） |
| `backups[].modified_time` | string | 修改时间 |
| `backups[].date` | string | 日期 |

**请求示例**
```json
{
  "action": "backup_list",
  "request_id": "bk-002"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_list",
  "request_id": "bk-002",
  "message": "共 5 个备份",
  "data": {
    "total": 5,
    "backups": [
      {
        "file_name": "rag_backup_20260704_100000.zip",
        "remote_path": "/rag_backup/rag_backup_20260704_100000.zip",
        "size": 1048576,
        "modified_time": "2026-07-04 10:00:00",
        "date": "2026-07-04"
      }
    ]
  }
}
```

---

### `backup_restore`
**功能描述**：从指定的 Alist 远程备份文件恢复。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `remote_path` | string | 是 | - | 备份文件远程路径 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `restored_hash` | string | 恢复后校验哈希 |

**请求示例**
```json
{
  "action": "backup_restore",
  "request_id": "bk-003",
  "data": {
    "remote_path": "/rag_backup/rag_backup_20260704_100000.zip"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_restore",
  "request_id": "bk-003",
  "message": "恢复成功",
  "data": {
    "success": true,
    "restored_hash": "a1b2c3d4"
  }
}
```

---

### `backup_cleanup`
**功能描述**：清理旧备份，仅保留最近 `keep_count` 个。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `keep_count` | int | 否 | `10` | 保留数量 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `deleted_count` | int | 已删除数量 |
| `keep_count` | int | 保留数量 |

**请求示例**
```json
{
  "action": "backup_cleanup",
  "request_id": "bk-004",
  "data": {
    "keep_count": 5
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_cleanup",
  "request_id": "bk-004",
  "message": "已删除 3 个旧备份",
  "data": {
    "deleted_count": 3,
    "keep_count": 5
  }
}
```

---

### `backup_status`
**功能描述**：获取当前 Alist 备份配置与状态。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `alist_api_url` | string | Alist API 地址 |
| `alist_backup_storage_name` | string | 存储名 |
| `alist_backup_remote_path` | string | 远程备份路径 |
| `alist_backup_interval_hours` | int | 自动备份周期 |
| `last_backup_time` | string | 上次备份时间 |
| `last_zip_hash` | string | 上次备份包哈希 |
| `tracked_shards` | int | 已追踪分片数 |
| `config_loaded` | bool | 是否已配置 Alist |

**请求示例**
```json
{
  "action": "backup_status",
  "request_id": "bk-005"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_status",
  "request_id": "bk-005",
  "message": "备份状态已获取",
  "data": {
    "alist_api_url": "http://127.0.0.1:5244/api",
    "alist_backup_storage_name": "rag_backup",
    "alist_backup_remote_path": "/rag_backup",
    "alist_backup_interval_hours": 24,
    "last_backup_time": "2026-07-04 08:00:00",
    "last_zip_hash": "a1b2c3d4",
    "tracked_shards": 2,
    "config_loaded": true
  }
}
```

---

### `backup_kb`
**功能描述**：按知识库备份。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | `"default"` | 知识库 ID |
| `force_full` | bool | 否 | `false` | 是否强制全量 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `kb_id` | string | 知识库 ID |
| `total_shards` | int | 总分片数 |
| `changed_shards` | int | 变化分片数 |
| `zip_hash` | string | 备份包哈希 |
| `zip_size` | long | 备份包大小 |
| `remote_path` | string | 远程路径 |

**请求示例**
```json
{
  "action": "backup_kb",
  "request_id": "bk-006",
  "data": {
    "kb_id": "default",
    "force_full": false
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_kb",
  "request_id": "bk-006",
  "message": "知识库 default 备份成功",
  "data": {
    "success": true,
    "kb_id": "default",
    "total_shards": 2,
    "changed_shards": 1,
    "zip_hash": "a1b2c3d4",
    "zip_size": 1048576,
    "remote_path": "/rag_backup/default_20260704_100000.zip"
  }
}
```

---

### `restore_kb`
**功能描述**：按知识库从指定备份文件恢复。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 是 | - | 知识库 ID |
| `remote_path` | string | 是 | - | 备份文件远程路径 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `kb_id` | string | 知识库 ID |
| `restored_hash` | string | 恢复后哈希 |

**请求示例**
```json
{
  "action": "restore_kb",
  "request_id": "bk-007",
  "data": {
    "kb_id": "default",
    "remote_path": "/rag_backup/default_20260704_100000.zip"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "restore_kb",
  "request_id": "bk-007",
  "message": "恢复成功",
  "data": {
    "success": true,
    "kb_id": "default",
    "restored_hash": "a1b2c3d4"
  }
}
```

---

### `list_kb_backups`
**功能描述**：列出指定知识库的所有备份。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `kb_id` | string | 否 | `"default"` | 知识库 ID |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `kb_id` | string | 知识库 ID |
| `backups` | array[object] | 备份列表 |
| `backups[].file_name` | string | 文件名 |
| `backups[].remote_path` | string | 远程路径 |
| `backups[].size` | long | 大小（字节） |
| `backups[].size_mb` | float | 大小（MB） |
| `backups[].modified_time` | string | 修改时间 |
| `backups[].date` | string | 日期 |

**请求示例**
```json
{
  "action": "list_kb_backups",
  "request_id": "bk-008",
  "data": {
    "kb_id": "default"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "list_kb_backups",
  "request_id": "bk-008",
  "message": "知识库 default 共 3 个备份",
  "data": {
    "kb_id": "default",
    "backups": [
      {
        "file_name": "default_20260704_100000.zip",
        "remote_path": "/rag_backup/default_20260704_100000.zip",
        "size": 1048576,
        "size_mb": 1.0,
        "modified_time": "2026-07-04 10:00:00",
        "date": "2026-07-04"
      }
    ]
  }
}
```

---

### `backup_all`
**功能描述**：对所有知识库执行批量备份。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `force_full` | bool | 否 | `false` | 是否强制全量 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `elapsed_seconds` | double | 耗时（秒） |
| `results` | object | 以知识库 ID 为键的备份结果字典 |
| `results[KB_ID].success` | bool | 该知识库是否成功 |
| `results[KB_ID].message` | string | 结果消息 |
| `results[KB_ID].total_shards` | int | 总分片数 |
| `results[KB_ID].changed_shards` | int | 变化分片数 |
| `results[KB_ID].zip_hash` | string | 备份包哈希 |
| `results[KB_ID].remote_path` | string | 远程路径 |

**请求示例**
```json
{
  "action": "backup_all",
  "request_id": "bk-009",
  "data": {
    "force_full": false
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "backup_all",
  "request_id": "bk-009",
  "message": "全库批量备份完成",
  "data": {
    "success": true,
    "elapsed_seconds": 12.5,
    "results": {
      "default": {
        "success": true,
        "message": "备份成功",
        "total_shards": 2,
        "changed_shards": 1,
        "zip_hash": "a1b2c3d4",
        "remote_path": "/rag_backup/default_20260704_100000.zip"
      }
    }
  }
}
```

---

### `create_backup_all`
**功能描述**：创建全库统一备份包（将所有知识库打包为一个 zip）。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `elapsed_seconds` | double | 耗时（秒） |
| `zip_hash` | string | 备份包哈希 |
| `zip_size` | long | 备份包大小（字节） |
| `zip_size_mb` | float | 备份包大小（MB） |
| `remote_path` | string | 远程路径 |

**请求示例**
```json
{
  "action": "create_backup_all",
  "request_id": "bk-010"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "create_backup_all",
  "request_id": "bk-010",
  "message": "全库统一备份包创建成功",
  "data": {
    "success": true,
    "elapsed_seconds": 20.0,
    "zip_hash": "a1b2c3d4",
    "zip_size": 2097152,
    "zip_size_mb": 2.0,
    "remote_path": "/rag_backup/all_20260704_100000.zip"
  }
}
```

---

### `list_all_backups`
**功能描述**：列出所有全库统一备份包。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `backups` | array[object] | 备份列表 |
| `backups[].file_name` | string | 文件名 |
| `backups[].remote_path` | string | 远程路径 |
| `backups[].size` | long | 大小 |
| `backups[].size_mb` | float | 大小（MB） |
| `backups[].modified_time` | string | 修改时间 |
| `backups[].date` | string | 日期 |

**请求示例**
```json
{
  "action": "list_all_backups",
  "request_id": "bk-011"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "list_all_backups",
  "request_id": "bk-011",
  "message": "共 2 个全库统一备份",
  "data": {
    "backups": [
      {
        "file_name": "all_20260704_100000.zip",
        "remote_path": "/rag_backup/all_20260704_100000.zip",
        "size": 2097152,
        "size_mb": 2.0,
        "modified_time": "2026-07-04 10:00:00",
        "date": "2026-07-04"
      }
    ]
  }
}
```

---

### `restore_all`
**功能描述**：从全库统一备份包恢复所有知识库。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `remote_path` | string | 是 | - | 全库备份文件远程路径 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `elapsed_seconds` | double | 耗时（秒） |
| `results` | object | 以知识库 ID 为键的恢复结果字典 |
| `results[KB_ID].success` | bool | 该知识库是否成功 |
| `results[KB_ID].message` | string | 结果消息 |

**请求示例**
```json
{
  "action": "restore_all",
  "request_id": "bk-012",
  "data": {
    "remote_path": "/rag_backup/all_20260704_100000.zip"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "restore_all",
  "request_id": "bk-012",
  "message": "全库批量恢复完成",
  "data": {
    "success": true,
    "elapsed_seconds": 30.0,
    "results": {
      "default": {
        "success": true,
        "message": "恢复成功"
      }
    }
  }
}
```

---

## 10. 线程管理

### `thread_status`
**功能描述**：获取线程池管理器的当前状态。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `max_write_concurrency` | int | 最大写并发 |
| `max_read_concurrency` | int | 最大读并发 |
| `active_write_count` | int | 当前活跃写任务数 |
| `active_read_count` | int | 当前活跃读任务数 |
| `pending_tasks` | int | 排队任务数 |
| `running_tasks` | int | 运行中任务数 |
| `completed_tasks` | int | 已完成任务数 |
| `failed_tasks` | int | 失败任务数 |
| `cancelled_tasks` | int | 已取消任务数 |
| `cpu_cores` | int | CPU 核心数 |
| `total_memory_mb` | long | 总内存（MB） |
| `available_memory_mb` | long | 可用内存（MB） |
| `uptime_seconds` | int | 运行时长（秒） |
| `is_write_locked` | bool | 写是否被锁定 |
| `read_lock_count` | int | 读锁计数 |

**请求示例**
```json
{
  "action": "thread_status",
  "request_id": "th-001"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "thread_status",
  "request_id": "th-001",
  "message": "线程池状态: 写=0/4, 读=0/8",
  "data": {
    "max_write_concurrency": 4,
    "max_read_concurrency": 8,
    "active_write_count": 0,
    "active_read_count": 0,
    "pending_tasks": 0,
    "running_tasks": 0,
    "completed_tasks": 12,
    "failed_tasks": 0,
    "cancelled_tasks": 0,
    "cpu_cores": 8,
    "total_memory_mb": 16384,
    "available_memory_mb": 8192,
    "uptime_seconds": 3600,
    "is_write_locked": false,
    "read_lock_count": 0
  }
}
```

---

### `thread_tasks`
**功能描述**：获取所有任务的详细状态列表。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `total` | int | 任务总数 |
| `tasks` | array[object] | 任务列表 |
| `tasks[].id` | string | 任务 ID |
| `tasks[].description` | string | 任务描述 |
| `tasks[].type` | string | 任务类型：`Read` / `Write` |
| `tasks[].status` | string | 任务状态：`Pending` / `Running` / `Completed` / `Failed` / `Cancelled` |
| `tasks[].created_at` | string | 创建时间 |
| `tasks[].started_at` | string | 开始时间 |
| `tasks[].duration_ms` | int | 已运行时长（毫秒） |
| `tasks[].error_message` | string | 错误信息，无错误为空 |

**请求示例**
```json
{
  "action": "thread_tasks",
  "request_id": "th-002"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "thread_tasks",
  "request_id": "th-002",
  "message": "共 3 个任务",
  "data": {
    "total": 3,
    "tasks": [
      {
        "id": "task-001",
        "description": "ingest file A",
        "type": "Write",
        "status": "Completed",
        "created_at": "2026-07-04 10:00:00",
        "started_at": "2026-07-04 10:00:01",
        "duration_ms": 1200,
        "error_message": ""
      }
    ]
  }
}
```

---

### `thread_cancel`
**功能描述**：取消指定任务。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `task_id` | string | 是 | - | 任务 ID |

**响应数据字段**：无

**请求示例**
```json
{
  "action": "thread_cancel",
  "request_id": "th-003",
  "data": {
    "task_id": "task-001"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "thread_cancel",
  "request_id": "th-003",
  "message": "任务取消请求已发送"
}
```

---

### `thread_adjust`
**功能描述**：动态调整最大写并发数（1-32）。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `max_write_concurrency` | int | 是 | - | 新的写并发数，范围 1-32 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `max_write_concurrency` | int | 当前最大写并发 |
| `max_read_concurrency` | int | 当前最大读并发 |

**请求示例**
```json
{
  "action": "thread_adjust",
  "request_id": "th-004",
  "data": {
    "max_write_concurrency": 6
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "thread_adjust",
  "request_id": "th-004",
  "message": "写并发已调整为 6",
  "data": {
    "max_write_concurrency": 6,
    "max_read_concurrency": 8
  }
}
```

---

## 11. 文件/非结构化处理

### `file_parse`
**功能描述**：仅解析文件为段落，不入库，用于预览。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `file_path` | string | 是 | - | 本地文件绝对路径 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `file_path` | string | 文件路径 |
| `total_sections` | int | 段落总数 |
| `total_chars` | int | 总字符数 |
| `sections` | array[object] | 解析出的段落 |
| `sections[].heading` | string | 段落标题 |
| `sections[].content` | string | 段落内容 |
| `sections[].level` | int | 标题级别 |
| `sections[].content_length` | int | 内容长度 |

**请求示例**
```json
{
  "action": "file_parse",
  "request_id": "fl-001",
  "data": {
    "file_path": "C:/docs/intro.md"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "file_parse",
  "request_id": "fl-001",
  "message": "解析完成: 3 个段落",
  "data": {
    "file_path": "C:/docs/intro.md",
    "total_sections": 3,
    "total_chars": 256,
    "sections": [
      {
        "heading": "概述",
        "content": "RAG 是检索增强生成...",
        "level": 1,
        "content_length": 120
      }
    ]
  }
}
```

---

### `file_audit`
**功能描述**：解析文件并进行文本质量审核，返回审核报告，不入库。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `file_path` | string | 是 | - | 本地文件绝对路径 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `file_path` | string | 文件路径 |
| `total_sections` | int | 总段落数 |
| `passed_count` | int | 通过数 |
| `rejected_count` | int | 拒绝数 |
| `warning_count` | int | 警告数 |
| `has_severe_issues` | bool | 是否存在严重问题 |
| `report` | string | 可读审核报告 |
| `rejected_details` | array[object] | 拒绝段落详情 |
| `rejected_details[].heading` | string | 标题 |
| `rejected_details[].content_length` | int | 内容长度 |
| `rejected_details[].garble_rate` | double | 乱码率 |
| `rejected_details[].issues` | array[object] | 问题列表 |
| `rejected_details[].issues[].type` | string | 问题类型 |
| `rejected_details[].issues[].severity` | string | 严重级别 |
| `rejected_details[].issues[].message` | string | 问题描述 |
| `rejected_details[].issues[].sample` | string | 样例文本 |
| `warning_details` | array[object] | 警告段落详情（结构同 `rejected_details`，但 `issues` 中无 `sample`） |

**请求示例**
```json
{
  "action": "file_audit",
  "request_id": "fl-002",
  "data": {
    "file_path": "C:/docs/intro.md"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "file_audit",
  "request_id": "fl-002",
  "message": "审核完成: 通过 2, 拒绝 1, 警告 0",
  "data": {
    "file_path": "C:/docs/intro.md",
    "total_sections": 3,
    "passed_count": 2,
    "rejected_count": 1,
    "warning_count": 0,
    "has_severe_issues": true,
    "report": "审核报告...",
    "rejected_details": [
      {
        "heading": "",
        "content_length": 5,
        "garble_rate": 0.8,
        "issues": [
          {
            "type": "garble",
            "severity": "High",
            "message": "乱码率过高",
            "sample": "abc12"
          }
        ]
      }
    ],
    "warning_details": []
  }
}
```

---

### `file_ingest`
**功能描述**：解析文件 → 审核 → 入库的完整流程。当前实现固定写入默认知识库，暂不支持 `kb_id` 与 `tags` 参数。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `file_path` | string | 是 | - | 本地文件绝对路径 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `success` | bool | 是否成功 |
| `file_path` | string | 文件路径 |
| `file_extension` | string | 文件扩展名 |
| `file_size_bytes` | long | 文件大小 |
| `total_sections` | int | 解析段落数 |
| `total_raw_chars` | int | 原始字符数 |
| `ingest_chunks` | int | 实际入库块数 |
| `elapsed_ms` | double | 耗时（毫秒） |
| `audit` | object | 审核结果 |
| `audit.total` | int | 总段落数 |
| `audit.passed` | int | 通过数 |
| `audit.rejected` | int | 拒绝数 |
| `audit.warning` | int | 警告数 |
| `audit.has_severe_issues` | bool | 是否有严重问题 |
| `audit.report` | string | 审核报告 |
| `ingest` | object | 入库结果 |
| `ingest.success` | bool | 入库是否成功 |
| `ingest.inserted` | int | 插入数 |
| `ingest.skipped` | int | 跳过数 |
| `ingest.message` | string | 入库消息 |

**请求示例**
```json
{
  "action": "file_ingest",
  "request_id": "fl-003",
  "data": {
    "file_path": "C:/docs/intro.md"
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "file_ingest",
  "request_id": "fl-003",
  "message": "文件入库成功",
  "data": {
    "success": true,
    "file_path": "C:/docs/intro.md",
    "file_extension": ".md",
    "file_size_bytes": 2048,
    "total_sections": 3,
    "total_raw_chars": 256,
    "ingest_chunks": 2,
    "elapsed_ms": 1200,
    "audit": {
      "total": 3,
      "passed": 3,
      "rejected": 0,
      "warning": 0,
      "has_severe_issues": false,
      "report": "审核通过"
    },
    "ingest": {
      "success": true,
      "inserted": 2,
      "skipped": 0,
      "message": "入库成功"
    }
  }
}
```

---

### `file_ingest_batch`
**功能描述**：批量文件入库。当前实现固定写入默认知识库，暂不支持 `kb_id` 与 `tags` 参数。

**请求参数**

| 字段 | 类型 | 必填 | 默认值 | 说明 |
|------|------|------|--------|------|
| `file_paths` | array[string] | 是 | - | 文件路径数组 |

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `total_files` | int | 文件总数 |
| `success_count` | int | 成功数 |
| `failed_count` | int | 失败数 |
| `total_inserted` | int | 总插入数 |
| `total_skipped` | int | 总跳过数 |
| `files` | array[object] | 每个文件的处理结果 |
| `files[].file_path` | string | 文件路径 |
| `files[].success` | bool | 是否成功 |
| `files[].message` | string | 结果消息 |
| `files[].sections` | int | 段落数 |
| `files[].chunks` | int | 入库块数 |
| `files[].elapsed_ms` | double | 耗时 |
| `files[].audit_passed` | int | 审核通过数 |
| `files[].audit_rejected` | int | 审核拒绝数 |
| `files[].ingest_inserted` | int | 插入数 |

**请求示例**
```json
{
  "action": "file_ingest_batch",
  "request_id": "fl-004",
  "data": {
    "file_paths": ["C:/docs/intro.md", "C:/docs/faq.md"]
  }
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "file_ingest_batch",
  "request_id": "fl-004",
  "message": "批量入库完成: 2/2 成功, 插入 5 条, 跳过 0 条",
  "data": {
    "total_files": 2,
    "success_count": 2,
    "failed_count": 0,
    "total_inserted": 5,
    "total_skipped": 0,
    "files": [
      {
        "file_path": "C:/docs/intro.md",
        "success": true,
        "message": "入库成功",
        "sections": 3,
        "chunks": 2,
        "elapsed_ms": 1200,
        "audit_passed": 3,
        "audit_rejected": 0,
        "ingest_inserted": 2
      },
      {
        "file_path": "C:/docs/faq.md",
        "success": true,
        "message": "入库成功",
        "sections": 2,
        "chunks": 3,
        "elapsed_ms": 900,
        "audit_passed": 2,
        "audit_rejected": 0,
        "ingest_inserted": 3
      }
    ]
  }
}
```

---

## 12. 其他

### `ping`
**功能描述**：心跳检测，返回服务器当前时间。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `server_time` | string | 服务器当前时间 |

**请求示例**
```json
{
  "action": "ping",
  "request_id": "sys-001"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "ping",
  "request_id": "sys-001",
  "message": "pong",
  "data": {
    "server_time": "2026-07-04 10:00:00"
  }
}
```

---

### `status`
**功能描述**：获取服务器运行状态。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `online_clients` | int | 当前在线客户端数 |
| `registered_actions` | array[string] | 已注册 Action 列表 |
| `uptime` | string | 服务器当前时间 |

**请求示例**
```json
{
  "action": "status",
  "request_id": "sys-002"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "status",
  "request_id": "sys-002",
  "message": "服务器运行中",
  "data": {
    "online_clients": 3,
    "registered_actions": ["ping", "status", "recall", "ingest"],
    "uptime": "2026-07-04 10:00:00"
  }
}
```

---

### `list_actions`
**功能描述**：列出服务器当前所有已注册的 Action。

**请求参数**：无

**响应数据字段**

| 字段 | 类型 | 说明 |
|------|------|------|
| `actions` | array[string] | Action 名称列表 |

**请求示例**
```json
{
  "action": "list_actions",
  "request_id": "sys-003"
}
```

**响应示例**
```json
{
  "type": "response",
  "action": "list_actions",
  "request_id": "sys-003",
  "message": "已注册的操作列表",
  "data": {
    "actions": ["ping", "status", "list_actions", "recall", "ingest"]
  }
}
```

---

## 13. 常见错误响应

当请求失败时，服务端返回 `type: error`，例如：

```json
{
  "type": "error",
  "action": "ingest",
  "request_id": "in-001",
  "message": "缺少 text 参数",
  "data": null
}
```

常见错误原因：
- 缺少必填参数
- 参数类型不正确
- 目标知识库/分片/条目不存在
- 嵌入/重排序/Alist 服务连接失败
- 并发调整超出 1-32 范围
- 默认知识库禁止更新或删除
