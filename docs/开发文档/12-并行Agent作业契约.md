# 并行 Agent 作业契约（无定时）

> CatalogVersion：`3.2.0`  
> 范围：**并行入队 + 结果回收**。不含 cron/delay。  
> 作业在单次 Run 内并发执行，创建后立即返回编号。

## 1. 目标

| 能力 | 支持 |
| --- | --- |
| 多子 Agent 入队 | ✅ `create` / `create_many` |
| 立即返回 jobId | ✅ |
| 状态查询 | ✅ `status` |
| **结果回收** | ✅ `result` / `wait` |
| 取消 | ✅ `cancel`（`cancelling` → `cancelled`） |
| 超时 | ✅ job `timeoutMs` + wait `timeoutMs` |
| 单 Run 作业上限 | ✅ 默认 64 |
| 定时调度 | ❌ |

## 2. 工具

| Tool ID | 作用 |
| --- | --- |
| `mcli_agent_job_create` | 创建 1 个作业 |
| `mcli_agent_job_create_many` | 批量创建（先全量校验再入队） |
| `mcli_agent_job_status` | 查状态 |
| `mcli_agent_job_result` | 回收；`jobId` 或 `jobIds` |
| `mcli_agent_job_wait` | 等待终态后回收；**未知 jobId 立即失败** |
| `mcli_agent_job_cancel` | 请求取消 |

同步短路径：`mcli_delegate_agent`。

## 3. 状态机

```text
pending → running → completed
    │         │  ↘ failed
    │         │  ↘ timed_out
    └─────────┴→ cancelling → cancelled
```

- **终态**：`completed` / `failed` / `cancelled` / `timed_out`
- **`cancelling`**：已请求取消，Worker 未停完；`result` 此时 `ready=false`
- **`cancel`**：best-effort；副作用可能仍在收尾，回收以终态 `cancelled` 为准

## 4. 回收约定

### `result`

查询取得有效快照时 `ToolResult.Success=true`，表示主智能体可以读取 JSON。JSON 的 `success` 表示作业是否成功。查询参数无效、未知编号或权限拒绝仍按工具错误处理。

| 情况 | `ready` | JSON `success` |
| --- | --- | --- |
| 未终态 / cancelling | false | false |
| `completed` | true | true |
| 其它终态 | true | false |
| 批量：全部 completed | — | true；否则 false |

`wait` 和 `result` 中，`failed` 仍可带 `result`。例如命令审批被拒绝后子智能体给出说明，作业会保留该说明和工具证据，`error` 指出失败工具、调用 ID 和可用的错误码。先判断 `state`，再核对实际产物；有回复不等于交付成功，失败也不代表没有写过文件。

### `wait`

| 字段 | 含义 |
| --- | --- |
| `allTerminal` | 全部终态 |
| `allSucceeded` | 全部 `completed` |
| `timedOut` | 等待超时 |
| JSON `success` | **`allTerminal && allSucceeded`** |

未知 `jobId`：**不空等**，立即 `success=false` + 错误信息。

## 5. 限制

| 项 | 默认 |
| --- | --- |
| 并发池（排队进入 running） | 8 |
| 单 Run 非终态作业上限 | 64 |
| Job 默认超时 | 不单独限时；显式 `timeoutMs` 最小 1000，从取得执行槽后计时 |
| Wait 默认超时 | 不单独限时；显式 `timeoutMs` 最小 100，只结束本次等待，不取消作业 |
| Dispose 排空等待 | 30_000 ms |

`create_many`：任一请求非法 → **全部不入队**。容量不足 → 抛错且不入队。

直接委派、并行作业和计划分派默认继承父级可委派工具，保留角色限制，排除记忆写入、兄弟作业控制、再次委派及计划管理。`allowedToolIds` 只能收窄，`[]` 禁用工具。实际调用仍受宿主授权、审批和撤销约束。等待和作业均受父 Run 生命周期约束。

## 6. 推荐流程

```text
mcli_agent_job_create_many → jobIds
mcli_agent_job_wait { jobIds, timeoutMs }
  → 逐项检查 jobs[].state、result 和 error；只继续等待未完成项，重派前核对已有交付
```

## 7. 生命周期

- 作用域：单个 Runtime Run  
- Run 结束 `DisposeAsync`：对全部 job 请求 cancel，并等待 in-flight 排空（有上限）  
- 无跨进程持久化  

## 8. 测试

`AgentJobCoordinatorTests`：并行回收、未就绪、cancelling、未知 id 快失败、上限、create_many 校验、失败 AllSucceeded、Dispose 排空。
