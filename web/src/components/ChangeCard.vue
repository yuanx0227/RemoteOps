<template>
  <div class="change-card" :class="change.status">
    <div class="head">
      <el-icon class="head-icon"><Operation /></el-icon>
      <span class="what">{{ title }}</span>
      <el-tag size="small" :type="status.type" effect="light">{{ status.text }}</el-tag>
      <span class="muted id">#{{ change.id }}</span>
    </div>

    <div class="reason"><span class="muted">理由</span>{{ change.reason }}</div>

    <template v-if="change.status === 'pending'">
      <div class="actions">
        <span class="muted hint">{{ pendingHint }}</span>
        <el-button size="small" :disabled="busy" @click="reject">拒绝</el-button>
        <el-tooltip :disabled="!approveBlocked" :content="approveBlocked" placement="top">
          <span>
            <el-button size="small" type="warning" :loading="busy === 'approve'" :disabled="!!approveBlocked || !!busy" @click="approve">
              执行
            </el-button>
          </span>
        </el-tooltip>
      </div>
    </template>

    <div v-else-if="change.status === 'approved'" class="state-line">
      <el-icon class="is-loading"><Loading /></el-icon>
      <span>{{ change.decidedBy }} 已确认，现场正在执行……</span>
    </div>

    <template v-else-if="hasResult">
      <div class="state-line muted">
        {{ change.decidedBy }} 确认执行 · {{ formatTime(change.finishedAt) }}
      </div>
      <details class="output" :open="change.status !== 'executed'">
        <summary>现场返回</summary>
        <pre>{{ change.output || '（无输出）' }}</pre>
      </details>
    </template>

    <div v-else-if="change.status === 'rejected'" class="state-line muted">
      {{ change.decidedBy }} 拒绝了，没有执行 · {{ formatTime(change.decidedAt) }}
    </div>
    <div v-else-if="change.status === 'expired'" class="state-line muted">没有人确认，已作废，没有执行</div>
  </div>
</template>

<script setup>
import { computed, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Loading, Operation } from '@element-plus/icons-vue'
import { api, formatTime, session } from '../api'

const props = defineProps({
  change: { type: Object, required: true },
  caseId: { type: [String, Number], required: true },
  siteName: { type: String, default: '' },
  caseOpen: Boolean,
  running: Boolean,
})

const busy = ref('')

const toolNames = { restart_service: '重启服务' }
const statusMap = {
  pending: { text: '待确认', type: 'warning' },
  approved: { text: '执行中', type: 'primary' },
  executed: { text: '已执行', type: 'success' },
  failed: { text: '执行失败', type: 'danger' },
  denied: { text: '现场拒绝', type: 'danger' },
  rejected: { text: '已拒绝', type: 'info' },
  expired: { text: '已过期', type: 'info' },
}

const title = computed(() => {
  const name = toolNames[props.change.tool]
  if (!name) return props.change.summary
  const target = props.change.summary.slice(props.change.tool.length).trim()
  return `${name} ${target}`.trim()
})
const status = computed(() => statusMap[props.change.status] || { text: props.change.status, type: 'info' })
const hasResult = computed(() => ['executed', 'failed', 'denied'].includes(props.change.status))
const canApprove = computed(() => !!session.user?.canApproveChanges)

const pendingHint = computed(() => {
  const until = new Date(props.change.expiresAt)
  const time = until.toLocaleTimeString('zh-CN', { hour12: false, hour: '2-digit', minute: '2-digit' })
  return canApprove.value ? `需要你确认，${time} 前有效` : `需要有批准权限的运维确认，${time} 前有效`
})

const approveBlocked = computed(() => {
  if (!props.caseOpen) return 'case 已结案'
  if (!canApprove.value) return '你没有批准变更的权限'
  if (props.running) return 'agent 正在排查，等它答完再确认'
  return ''
})

async function approve() {
  try {
    await ElMessageBox.confirm(
      `将在 ${props.siteName || '现场'} 执行：${title.value}。执行前现场还会检查前置条件。确认执行吗？`,
      '确认变更',
      { type: 'warning', confirmButtonText: '执行', cancelButtonText: '取消' },
    )
  } catch {
    return
  }
  await act('approve')
}

async function reject() {
  await act('reject')
}

async function act(action) {
  busy.value = action
  try {
    await api.post(`/api/cases/${props.caseId}/changes/${props.change.id}/${action}`)
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    busy.value = ''
  }
}
</script>

<style scoped>
.change-card {
  margin: 12px 0;
  border: 1px solid var(--border);
  border-left: 3px solid var(--el-color-warning);
  border-radius: 10px;
  padding: 10px 14px;
  background: var(--surface-muted);
  font-size: 14px;
}
.change-card.executed {
  border-left-color: var(--el-color-success);
}
.change-card.failed,
.change-card.denied {
  border-left-color: var(--el-color-danger);
}
.change-card.rejected,
.change-card.expired {
  border-left-color: var(--border-strong);
}
.change-card.approved {
  border-left-color: var(--el-color-primary);
}
.head {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}
.head-icon {
  color: var(--text-secondary);
}
.what {
  font-weight: 600;
  word-break: break-all;
}
.id {
  margin-left: auto;
  font-size: 12px;
}
.reason {
  margin-top: 6px;
  line-height: 1.7;
  white-space: pre-wrap;
  word-break: break-word;
}
.reason .muted {
  margin-right: 8px;
}
.actions {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 8px;
  margin-top: 10px;
  flex-wrap: wrap;
}
.hint {
  margin-right: auto;
  font-size: 12px;
}
.state-line {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-top: 8px;
  font-size: 13px;
}
.output {
  margin-top: 6px;
  font-size: 13px;
}
.output summary {
  cursor: pointer;
  color: var(--text-secondary);
}
.output pre {
  margin: 6px 0 0;
  padding: 8px 10px;
  max-height: 260px;
  overflow: auto;
  border-radius: 6px;
  background: var(--surface);
  border: 1px solid var(--border);
  white-space: pre-wrap;
  word-break: break-all;
  font-size: 12px;
}
</style>
