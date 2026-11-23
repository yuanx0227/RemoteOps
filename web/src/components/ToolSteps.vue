<template>
  <div class="steps" :class="{ expanded }">
    <button class="steps-head" type="button" @click="expanded = !expanded">
      <span v-if="running" class="spinner" />
      <el-icon v-else class="head-icon"><Finished /></el-icon>
      <span class="head-text">{{ headText }}<span v-if="toolNames" class="head-tools">：{{ toolNames }}</span></span>
      <span v-if="!running && steps.length" class="head-time">{{ formatMs(totalMs) }}</span>
      <el-icon class="chevron"><ArrowRight /></el-icon>
    </button>

    <div v-show="expanded" class="steps-body">
      <div v-for="(s, i) in steps" :key="s.id" class="step">
        <div class="rail">
          <span class="node" :class="s.data.status" />
          <span v-if="i < steps.length - 1 || running" class="line" />
        </div>
        <div class="step-main">
          <button class="step-head" type="button" @click="toggle(s.id)">
            <span class="step-name">{{ toolLabels[s.data.name] || s.data.name }}</span>
            <code class="step-tool">{{ s.data.name }}</code>
            <span class="step-args">{{ shortArgs(s.data.args) }}</span>
            <span class="step-right">
              <span class="badge" :class="s.data.source === '云端' ? 'cloud' : 'site'">{{ s.data.source }}</span>
              <span v-if="s.data.status !== 'ok'" class="badge bad">{{ statusText[s.data.status] || s.data.status }}</span>
              <span class="duration">{{ formatMs(s.data.durationMs) }}</span>
              <el-icon class="step-chevron" :class="{ open: open.has(s.id) }"><ArrowRight /></el-icon>
            </span>
          </button>
          <div v-if="open.has(s.id)" class="step-detail">
            <div class="detail-label">参数</div>
            <pre class="mono">{{ prettyArgs(s.data.args) }}</pre>
            <div class="detail-label">结果</div>
            <pre class="mono">{{ s.data.output }}</pre>
          </div>
        </div>
      </div>

      <div v-if="running" class="step">
        <div class="rail"><span class="node pending" /></div>
        <div class="step-main progress">{{ progressText }}</div>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, reactive, ref, watch } from 'vue'
import { ArrowRight, Finished } from '@element-plus/icons-vue'
import { toolLabels } from '../caseStore'

const props = defineProps({
  steps: { type: Array, default: () => [] },
  running: Boolean,
  progressText: { type: String, default: '' },
})

// 排查进行中时展开，方便看 agent 在做什么；结束后收起，把注意力留给结论。
const expanded = ref(props.running)
watch(() => props.running, (r) => (expanded.value = r))
const open = reactive(new Set())

const statusText = { error: '出错', denied: '被拒绝' }

const totalMs = computed(() => props.steps.reduce((sum, s) => sum + (s.data.durationMs || 0), 0))

const headText = computed(() => {
  const n = props.steps.length
  if (props.running) return n ? `正在排查 · 已查 ${n} 步` : '正在排查'
  const failed = props.steps.filter((s) => s.data.status !== 'ok').length
  return `查了 ${n} 步${failed ? `（${failed} 步失败）` : ''}`
})

// 收起时一行里列出用到的工具（去重），窄屏放不下会被省略号截断。
const toolNames = computed(() => {
  if (props.running || !props.steps.length) return ''
  return [...new Set(props.steps.map((s) => toolLabels[s.data.name] || s.data.name))].join('、')
})

function toggle(id) {
  open.has(id) ? open.delete(id) : open.add(id)
}

function shortArgs(raw) {
  try {
    const obj = JSON.parse(raw)
    const s = Object.entries(obj).map(([k, v]) => `${k}=${typeof v === 'string' ? v : JSON.stringify(v)}`).join('  ')
    return s.replace(/\s+/g, ' ')
  } catch {
    return (raw || '').replace(/\s+/g, ' ')
  }
}

function prettyArgs(raw) {
  try {
    return JSON.stringify(JSON.parse(raw), null, 2)
  } catch {
    return raw
  }
}

function formatMs(ms) {
  ms = ms || 0
  return ms < 1000 ? `${ms}ms` : `${(ms / 1000).toFixed(1)}s`
}
</script>

<style scoped>
.steps {
  margin-bottom: 10px;
}
.steps-head {
  display: flex;
  align-items: center;
  gap: 6px;
  max-width: 100%;
  padding: 4px 8px 4px 0;
  border: none;
  border-radius: 8px;
  background: transparent;
  font: inherit;
  font-size: 13px;
  color: var(--text-secondary);
  cursor: pointer;
  text-align: left;
}
.steps-head:hover {
  color: var(--text);
}
.head-icon {
  color: var(--text-muted);
}
.head-text {
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.head-time {
  color: var(--text-muted);
  white-space: nowrap;
}
.head-time::before {
  content: '· ';
}
.chevron {
  transition: transform 0.15s;
  color: var(--text-muted);
  flex-shrink: 0;
}
.expanded .chevron {
  transform: rotate(90deg);
}
.steps-body {
  margin-top: 6px;
  padding: 10px 14px 6px;
  border: 1px solid var(--border);
  border-radius: 12px;
}
.step {
  display: flex;
  gap: 10px;
}
.rail {
  display: flex;
  flex-direction: column;
  align-items: center;
  width: 12px;
  flex-shrink: 0;
  padding-top: 9px;
}
.node {
  width: 9px;
  height: 9px;
  border-radius: 50%;
  background: var(--el-color-success);
  flex-shrink: 0;
}
.node.error {
  background: var(--el-color-danger);
}
.node.denied {
  background: var(--el-color-warning);
}
.node.pending {
  background: var(--text-muted);
  animation: blink 1s ease-in-out infinite;
}
.line {
  flex: 1;
  width: 1px;
  background: var(--border);
  margin-top: 4px;
  min-height: 12px;
}
.step-main {
  flex: 1;
  min-width: 0;
  padding-bottom: 6px;
}
.step-main.progress {
  font-size: 13px;
  color: var(--text-muted);
  padding-top: 4px;
}
.step-head {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  border: none;
  background: transparent;
  font: inherit;
  font-size: 13px;
  padding: 4px 6px;
  margin-left: -6px;
  border-radius: 6px;
  cursor: pointer;
  text-align: left;
  color: var(--text);
}
.step-head:hover {
  background: var(--surface-muted);
}
.step-name {
  white-space: nowrap;
  font-weight: 500;
}
.step-tool {
  font-family: var(--mono);
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
}
.step-args {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: var(--text-muted);
  font-family: var(--mono);
  font-size: 12px;
}
.step-right {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
}
.badge {
  font-size: 11px;
  padding: 1px 6px;
  border-radius: 4px;
  line-height: 18px;
}
.badge.site {
  background: var(--surface-muted);
  color: var(--text-secondary);
}
.badge.cloud {
  background: var(--el-color-warning-light-9);
  color: var(--el-color-warning-dark-2);
}
.badge.bad {
  background: var(--el-color-danger-light-9);
  color: var(--el-color-danger);
}
.duration {
  font-size: 12px;
  color: var(--text-muted);
  min-width: 42px;
  text-align: right;
}
.step-chevron {
  color: var(--text-muted);
  transition: transform 0.15s;
}
.step-chevron.open {
  transform: rotate(90deg);
}
.step-detail {
  padding: 4px 0 8px;
}
.detail-label {
  font-size: 12px;
  color: var(--text-muted);
  margin: 6px 0 4px;
}
.spinner {
  width: 13px;
  height: 13px;
  border: 2px solid var(--border-strong);
  border-top-color: var(--text);
  border-radius: 50%;
  animation: spin 0.8s linear infinite;
}
@keyframes spin {
  to { transform: rotate(360deg); }
}
@keyframes blink {
  0%, 100% { opacity: 1; }
  50% { opacity: 0.3; }
}
@media (max-width: 640px) {
  .head-tools,
  .step-tool,
  .step-args {
    display: none;
  }
  .step-name {
    flex: 1;
  }
}
</style>
