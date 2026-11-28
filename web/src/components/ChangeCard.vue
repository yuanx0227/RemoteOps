<template>
  <!-- 待确认：完整的确认框 -->
  <div v-if="change.status === 'pending'" class="approval">
    <div class="ap-kicker">
      <span class="ap-dot" />
      <span>等待你确认</span>
      <span class="ap-site">· {{ siteName }}</span>
    </div>

    <div class="ap-action">
      <span class="ap-verb">{{ action.verb }}</span>
      <code v-if="action.target && !action.block" class="ap-target">{{ action.target }}</code>
    </div>
    <!-- 命令原样显示（可能多行），运维确认的就是这段文字 -->
    <pre v-if="action.block" class="ap-command">{{ action.target }}</pre>

    <p class="ap-reason">{{ change.reason }}</p>

    <div class="ap-foot">
      <span class="ap-hint">{{ hint }}</span>
      <!-- 只读诊断命令（ping、tracert……）可以在这个 case 里不再询问（docs/adr/0018） -->
      <el-checkbox v-if="change.grantable" v-model="grant" size="small" class="ap-grant">本 case 内 {{ change.grantable }} 不再询问</el-checkbox>
      <button type="button" class="ap-btn ghost" :disabled="!!busy || !caseOpen" @click="act('reject')">拒绝</button>
      <button type="button" class="ap-btn primary" :disabled="!!busy || !!blocked" @click="act('approve', { grant })">
        <el-icon v-if="busy === 'approve'" class="is-loading"><Loading /></el-icon>
        允许执行
      </button>
    </div>
  </div>

  <!-- 已处理：收成一行，可以展开看理由和现场返回 -->
  <div v-else class="approval-done" :class="change.status">
    <div class="done-head">
      <button type="button" class="done-row" :aria-expanded="open" @click="open = !open">
        <el-icon class="done-icon" :class="{ 'is-loading': change.status === 'approved' }"><component :is="state.icon" /></el-icon>
        <span class="done-state">{{ state.text }}</span>
        <span v-if="change.autoApproved" class="auto-tag" title="这类命令在这个 case 里已允许不再询问，自动执行">自动</span>
        <span class="done-action">{{ action.verb }} <code v-if="action.target">{{ oneLine(action.target) }}</code></span>
        <span class="done-meta">{{ meta }}</span>
        <el-icon class="chevron" :class="{ open }"><ArrowRight /></el-icon>
      </button>
      <!-- 执行中可以中止：命令写错了、跑太久，或者不想等了（docs/adr/0015） -->
      <button v-if="change.status === 'approved'" type="button" class="stop-btn" :disabled="!!busy" title="中止执行" @click="cancelRun">
        <el-icon v-if="busy === 'cancel'" class="is-loading"><Loading /></el-icon>
        <span>{{ busy === 'cancel' ? '中止中' : '中止' }}</span>
      </button>
    </div>
    <div v-if="open" class="done-detail">
      <template v-if="action.block">
        <div class="detail-label">命令</div>
        <pre>{{ action.target }}</pre>
      </template>
      <div class="detail-label">理由</div>
      <p>{{ change.reason }}</p>
      <template v-if="change.output">
        <div class="detail-label">现场返回</div>
        <pre>{{ change.output }}</pre>
      </template>
    </div>
  </div>
</template>

<script setup>
import { computed, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowRight, CircleCheck, CircleClose, Clock, Loading, Remove, VideoPause, WarningFilled } from '@element-plus/icons-vue'
import { api } from '../api'

const props = defineProps({
  change: { type: Object, required: true },
  caseId: { type: [String, Number], required: true },
  siteName: { type: String, default: '' },
  caseOpen: Boolean,
})

const busy = ref('')
const grant = ref(false)
const open = ref(false)

const serviceVerbs = { start: '启动服务', stop: '停止服务', restart: '重启服务' }
const states = {
  approved: { text: '正在执行', icon: Loading },
  executed: { text: '已执行', icon: CircleCheck },
  failed: { text: '执行失败', icon: WarningFilled },
  denied: { text: '现场拒绝', icon: WarningFilled },
  rejected: { text: '已拒绝', icon: CircleClose },
  expired: { text: '已过期', icon: Clock },
  cancelled: { text: '已中止', icon: VideoPause },
}

/** 「重启服务」+「MSSQLSERVER」：动作和对象分开显示，对象用等宽字体。 */
const action = computed(() => {
  const { tool, args, summary } = props.change
  if (tool === 'service_control' && args?.name) return { verb: serviceVerbs[args.action] || args.action, target: args.name }
  if (tool === 'run_command' && args?.command) return { verb: '执行命令', target: args.command, block: true }
  return { verb: summary, target: '' }
})

/** 收起时只显示一行：多行命令把换行换成 ⏎。 */
const oneLine = (text) => text.replace(/\s*\n\s*/g, ' ⏎ ')

const state = computed(() => states[props.change.status] || { text: props.change.status, icon: Remove })

const blocked = computed(() => {
  if (!props.caseOpen) return 'case 已结案'
  return ''
})

const hint = computed(() => {
  if (blocked.value) return blocked.value
  const until = new Date(props.change.expiresAt).toLocaleTimeString('zh-CN', { hour12: false, hour: '2-digit', minute: '2-digit' })
  return `确认后在现场执行，${until} 前有效`
})

const meta = computed(() => {
  const c = props.change
  const time = c.finishedAt || c.decidedAt
  const hm = time ? new Date(time).toLocaleTimeString('zh-CN', { hour12: false, hour: '2-digit', minute: '2-digit' }) : ''
  return [c.decidedBy, hm, runTime(c)].filter(Boolean).join(' · ')
})

/** 执行用时：从运维确认（随即下发）到现场返回结果。拒绝、过期的没有执行，不显示。 */
function runTime(c) {
  if (!['executed', 'failed', 'denied', 'cancelled'].includes(c.status) || !c.decidedAt || !c.finishedAt) return ''
  const ms = new Date(c.finishedAt) - new Date(c.decidedAt)
  if (!(ms >= 0)) return ''
  if (ms < 1000) return `用时 ${ms}ms`
  if (ms < 60000) return `用时 ${(ms / 1000).toFixed(1)}s`
  return `用时 ${Math.floor(ms / 60000)}分${Math.floor((ms % 60000) / 1000)}秒`
}

/** 中止正在执行的变更。命令会被立刻结束（连同它拉起的子进程），可能只做了一半，所以先确认。 */
async function cancelRun() {
  try {
    await ElMessageBox.confirm('命令会被立刻结束，可能只执行了一部分。确定中止？', '中止执行', {
      confirmButtonText: '中止', cancelButtonText: '继续执行', type: 'warning',
    })
  } catch {
    return
  }
  await act('cancel')
}

async function act(kind, body) {
  busy.value = kind
  try {
    await api.post(`/api/cases/${props.caseId}/changes/${props.change.id}/${kind}`, body)
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    busy.value = ''
  }
}
</script>

<style scoped>
/* ---------- 待确认 ---------- */
.approval {
  margin: 14px 0 4px;
  padding: 14px 16px 12px;
  border: 1px solid var(--border-strong);
  border-radius: 14px;
  background: var(--surface-muted);
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.04), 0 4px 16px rgba(0, 0, 0, 0.04);
}
.ap-kicker {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 13px;
  color: var(--text-secondary);
}
.ap-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--el-color-warning);
  box-shadow: 0 0 0 3px color-mix(in srgb, var(--el-color-warning) 22%, transparent);
}
.ap-site {
  color: var(--text-muted);
}
.ap-action {
  display: flex;
  align-items: baseline;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 8px;
}
.ap-verb {
  font-size: var(--fs-body);
  font-weight: 600;
  color: var(--text);
}
.ap-target {
  font-family: var(--mono);
  font-size: 13px;
  padding: 2px 8px;
  border-radius: 6px;
  background: var(--code-inline-bg);
  color: var(--text);
  word-break: break-all;
}
.ap-command {
  margin: 8px 0 0;
  padding: 8px 10px;
  max-height: 240px;
  overflow: auto;
  border-radius: 8px;
  background: var(--code-bg);
  color: var(--text);
  font-family: var(--mono);
  font-size: 13px;
  line-height: 1.55;
  white-space: pre-wrap;
  word-break: break-all;
}
.ap-reason {
  margin: 8px 0 0;
  font-size: 14px;
  line-height: 1.65;
  color: var(--text-secondary);
  white-space: pre-wrap;
  word-break: break-word;
}
.ap-foot {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 14px;
}
.ap-hint {
  flex: 1;
  min-width: 0;
  font-size: 13px;
  color: var(--text-muted);
}
.ap-btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 32px;
  padding: 0 14px;
  border-radius: 999px;
  font-size: 13px;
  font-weight: 500;
  cursor: pointer;
  transition: background 0.15s, opacity 0.15s;
  white-space: nowrap;
}
.ap-btn:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}
.ap-btn.ghost {
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text);
}
.ap-btn.ghost:not(:disabled):hover {
  background: var(--hover);
}
.ap-btn.primary {
  border: 1px solid var(--accent);
  background: var(--accent);
  color: var(--on-accent);
}
.ap-btn.primary:not(:disabled):hover {
  opacity: 0.85;
}

/* ---------- 已处理 ---------- */
.approval-done {
  margin: 12px 0 4px;
  border: 1px solid var(--border);
  border-radius: 12px;
  overflow: hidden;
}
.done-head {
  display: flex;
  align-items: center;
}
.done-head .done-row {
  flex: 1;
  min-width: 0;
}
.stop-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex-shrink: 0;
  height: 26px;
  margin-right: 10px;
  padding: 0 10px;
  border: 1px solid var(--border-strong);
  border-radius: 999px;
  background: transparent;
  color: var(--el-color-danger);
  font-size: 13px;
  cursor: pointer;
  white-space: nowrap;
}
.stop-btn:not(:disabled):hover {
  background: color-mix(in srgb, var(--el-color-danger) 10%, transparent);
}
.stop-btn:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
.done-row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 9px 12px;
  border: none;
  background: transparent;
  color: var(--text);
  font: inherit;
  font-size: var(--fs-ui);
  text-align: left;
  cursor: pointer;
}
.done-row:hover {
  background: var(--hover);
}
.done-icon {
  flex-shrink: 0;
  font-size: 16px;
  color: var(--text-muted);
}
.executed .done-icon {
  color: var(--online);
}
.failed .done-icon,
.denied .done-icon {
  color: var(--el-color-danger);
}
.approved .done-icon {
  color: var(--text-secondary);
}
.done-state {
  flex-shrink: 0;
}
.auto-tag {
  flex-shrink: 0;
  padding: 0 6px;
  border-radius: 6px;
  font-size: var(--fs-aux);
  line-height: 1.6;
  color: var(--text-muted);
  background: var(--hover);
}
.ap-grant {
  margin-right: 4px;
}
.failed .done-state,
.denied .done-state {
  color: var(--el-color-danger);
}
.done-action {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: var(--text-secondary);
}
.done-action code {
  font-family: var(--mono);
  font-size: 13px;
}
.done-meta {
  margin-left: auto;
  flex-shrink: 0;
  font-size: 13px;
  color: var(--text-muted);
}
.chevron {
  flex-shrink: 0;
  color: var(--text-muted);
  transition: transform 0.15s;
}
.chevron.open {
  transform: rotate(90deg);
}
.done-detail {
  padding: 2px 14px 12px 36px;
  font-size: 13px;
}
.detail-label {
  margin-top: 8px;
  font-size: 13px;
  color: var(--text-muted);
}
.done-detail p {
  margin: 2px 0 0;
  line-height: 1.6;
  color: var(--text-secondary);
  white-space: pre-wrap;
}
.done-detail pre {
  margin: 4px 0 0;
  padding: 8px 10px;
  max-height: 260px;
  overflow: auto;
  border-radius: 8px;
  background: var(--code-bg);
  font-family: var(--mono);
  font-size: 13px;
  line-height: 1.55;
  white-space: pre-wrap;
  word-break: break-all;
}

@media (max-width: 768px) {
  .ap-foot {
    flex-wrap: wrap;
  }
  .ap-hint {
    flex-basis: 100%;
  }
  /* 「不再询问」单独一行，拒绝和允许并排，不会一个挤在勾选框旁边、一个掉到下一行。 */
  .ap-grant {
    flex-basis: 100%;
    margin-right: 0;
    height: auto;
    white-space: normal;
  }
  .ap-btn {
    flex: 1;
    justify-content: center;
  }
  .done-meta {
    display: none;
  }
  .done-detail {
    padding-left: 14px;
  }
}
</style>
