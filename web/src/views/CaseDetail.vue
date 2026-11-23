<template>
  <div class="page" v-if="kase">
    <div class="toolbar">
      <el-button text @click="router.push('/cases')">← 返回</el-button>
      <h1 class="page-title">#{{ kase.id }} {{ kase.title }}</h1>
      <span class="spacer" />
      <el-tag v-if="running" type="primary">排查中</el-tag>
      <el-tag v-else-if="kase.status === 'open'" type="info">进行中</el-tag>
      <el-tag v-else :type="ratingType[kase.rating] || 'info'">已结案{{ kase.rating ? '：' + ratingText[kase.rating] : '' }}</el-tag>
    </div>
    <div class="muted meta">
      站点：{{ kase.site.name }}（{{ kase.site.siteId }}） · 发起人：{{ kase.user }} · 现场版本：{{ kase.productVersion || '未上报' }}
      · 工具调用 {{ kase.toolCalls }} 次 · agent 用时 {{ formatSeconds(kase.agentSeconds) }}
    </div>

    <div class="timeline">
      <template v-for="e in visibleEvents" :key="e.id">
        <div v-if="e.kind === 'user'" class="row right">
          <div class="bubble user"><pre class="pre">{{ e.data.text }}</pre></div>
        </div>

        <div v-else-if="e.kind === 'tool'" class="row">
          <el-collapse class="tool">
            <el-collapse-item>
              <template #title>
                <span class="tool-title">
                  <el-tag size="small" :type="e.data.source === '云端' ? 'warning' : 'info'" effect="plain">{{ e.data.source }}</el-tag>
                  <b>{{ e.data.name }}</b>
                  <span class="muted args">{{ shortArgs(e.data.args) }}</span>
                  <el-tag size="small" :type="e.data.status === 'ok' ? 'success' : 'danger'">{{ e.data.status }}</el-tag>
                  <span class="muted">{{ e.data.durationMs }}ms</span>
                </span>
              </template>
              <div class="muted">参数</div>
              <pre class="mono">{{ prettyArgs(e.data.args) }}</pre>
              <div class="muted" style="margin-top: 8px">结果</div>
              <pre class="mono">{{ e.data.output }}</pre>
            </el-collapse-item>
          </el-collapse>
        </div>

        <div v-else-if="e.kind === 'answer'" class="row">
          <div class="bubble answer"><pre class="pre">{{ e.data.text }}</pre></div>
        </div>

        <div v-else-if="e.kind === 'error'" class="row">
          <el-alert :title="e.data.text" type="error" :closable="false" show-icon />
        </div>

        <div v-else-if="e.kind === 'closed'" class="row">
          <el-divider>
            <span class="muted">
              {{ e.data.note || '已结案' }}{{ e.data.rating ? '：' + ratingText[e.data.rating] : '' }}{{ e.data.failureReason ? `（${e.data.failureReason}）` : '' }}
              · {{ formatTime(e.time) }}
            </span>
          </el-divider>
          <div v-if="e.data.rootCause" class="muted root-cause">真实根因：{{ e.data.rootCause }}</div>
        </div>
      </template>

      <div v-if="running" class="row">
        <span class="muted thinking">⏳ {{ progressText }}</span>
      </div>
    </div>

    <div v-if="kase.status === 'open'" class="composer">
      <el-input v-model="text" type="textarea" :rows="3" :disabled="running"
        placeholder="追问或补充现象（Ctrl + Enter 发送）。新问题请新建排查。" @keydown.ctrl.enter="send" />
      <div class="actions">
        <el-button v-if="running" @click="cancel">停止</el-button>
        <el-button type="primary" :disabled="running || !text.trim()" @click="send">发送</el-button>
        <span class="spacer" />
        <el-button type="success" plain :disabled="running" @click="openClose">结案</el-button>
      </div>
    </div>

    <el-dialog v-model="closing.visible" title="结案" width="520px">
      <el-form label-position="top" @submit.prevent>
        <el-form-item label="agent 的结论对不对？">
          <el-radio-group v-model="closing.rating">
            <el-radio value="correct">答对</el-radio>
            <el-radio value="partial">部分对</el-radio>
            <el-radio value="wrong">答错</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item v-if="closing.rating && closing.rating !== 'correct'" label="没答对的主要原因">
          <el-select v-model="closing.failureReason" placeholder="选择原因" style="width: 100%">
            <el-option v-for="r in failureReasons" :key="r" :label="r" :value="r" />
          </el-select>
        </el-form-item>
        <el-form-item label="真实根因（用于评估准确率，建议填写）">
          <el-input v-model="closing.rootCause" type="textarea" :rows="3" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="closing.visible = false">取消</el-button>
        <el-button type="primary" @click="submitClose">结案</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { api, formatSeconds, formatTime, ratingText, ratingType } from '../api'

const props = defineProps({ id: String })
const router = useRouter()
const kase = ref(null)
const events = ref([])
const running = ref(false)
const text = ref('')
const failureReasons = ref([])
const closing = reactive({ visible: false, rating: '', failureReason: '', rootCause: '' })
let source = null

// 进度事件只用来显示"正在做什么"，不进入时间线。
const visibleEvents = computed(() => events.value.filter((e) => e.kind !== 'progress'))
const progressText = computed(() => {
  const last = events.value[events.value.length - 1]
  if (!last) return '排查中……'
  if (last.kind === 'progress') return last.data.text
  if (last.kind === 'tool') return '分析工具结果……'
  return '排查中……'
})

function addEvent(e) {
  if (events.value.some((x) => x.id === e.id)) return
  events.value.push(e)
  if (e.kind === 'closed') {
    reload()
  }
  scrollToBottom()
}

function scrollToBottom() {
  nextTick(() => window.scrollTo({ top: document.body.scrollHeight, behavior: 'smooth' }))
}

async function reload() {
  const data = await api.get(`/api/cases/${props.id}`)
  kase.value = data.case
  running.value = data.case.running
  for (const e of data.events) addEvent(e)
}

function connect() {
  const last = events.value.length ? events.value[events.value.length - 1].id : 0
  source = new EventSource(`/api/cases/${props.id}/stream?after=${last}`)
  source.addEventListener('event', (msg) => addEvent(JSON.parse(msg.data)))
  source.addEventListener('state', async (msg) => {
    const wasRunning = running.value
    running.value = JSON.parse(msg.data).running
    if (wasRunning && !running.value) {
      // 一轮结束后刷新统计（工具调用次数、用时）。
      const data = await api.get(`/api/cases/${props.id}`)
      kase.value = data.case
    }
  })
}

async function send() {
  if (!text.value.trim() || running.value) return
  try {
    await api.post(`/api/cases/${props.id}/messages`, { text: text.value })
    text.value = ''
    running.value = true
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function cancel() {
  await api.post(`/api/cases/${props.id}/cancel`)
}

function openClose() {
  Object.assign(closing, { visible: true, rating: '', failureReason: '', rootCause: '' })
}

async function submitClose() {
  try {
    await api.post(`/api/cases/${props.id}/close`, {
      rating: closing.rating,
      failureReason: closing.failureReason || null,
      rootCause: closing.rootCause,
    })
    closing.visible = false
    ElMessage.success('已结案')
    await reload()
  } catch (e) {
    ElMessage.error(e.message)
  }
}

function shortArgs(raw) {
  const s = (raw || '').replace(/\s+/g, ' ')
  return s.length > 80 ? s.slice(0, 80) + '…' : s
}

function prettyArgs(raw) {
  try {
    return JSON.stringify(JSON.parse(raw), null, 2)
  } catch {
    return raw
  }
}

onMounted(async () => {
  try {
    await reload()
    failureReasons.value = (await api.get('/api/meta')).failureReasons
    connect()
    scrollToBottom()
  } catch (e) {
    ElMessage.error(e.message)
  }
})

onBeforeUnmount(() => source?.close())
</script>

<style scoped>
.meta {
  margin: -8px 0 16px;
}
.timeline {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding-bottom: 16px;
}
.row {
  display: flex;
  flex-direction: column;
}
.row.right {
  align-items: flex-end;
}
.bubble {
  max-width: 85%;
  padding: 12px 16px;
  border-radius: 8px;
  box-sizing: border-box;
}
.bubble.user {
  background: #ecf5ff;
  border: 1px solid #d9ecff;
}
.bubble.answer {
  background: #fff;
  border: 1px solid #e4e7ed;
  max-width: 100%;
}
.tool {
  background: #fff;
  border: 1px solid #ebeef5;
  border-radius: 6px;
  padding: 0 12px;
}
.tool-title {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  overflow: hidden;
}
.args {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 520px;
}
.thinking {
  padding: 4px 0;
}
.root-cause {
  text-align: center;
  margin-top: -12px;
}
.composer {
  position: sticky;
  bottom: 0;
  background: var(--page-bg);
  padding: 12px 0 16px;
  border-top: 1px solid #e4e7ed;
}
.actions {
  display: flex;
  gap: 8px;
  margin-top: 8px;
}
.actions .spacer {
  flex: 1;
}
@media (max-width: 640px) {
  .bubble {
    max-width: 100%;
  }
  .args {
    display: none;
  }
}
</style>
