<template>
  <div class="chat" v-loading="!kase">
    <template v-if="kase">
      <header class="chat-head">
        <SidebarToggle />
        <span class="title-text" :title="kase.title">{{ kase.title }}</span>
        <el-tooltip v-if="contextUsage" placement="bottom" :show-after="150">
          <template #content>
            <div class="ctx-tip">
              <div class="ctx-tip-title">上下文窗口：</div>
              <div>{{ contextUsage.percent }}% 已用</div>
              <div>已用 {{ kTokens(contextUsage.used) }} tokens，共 {{ kTokens(contextUsage.window) }}</div>
            </div>
          </template>
          <span class="ctx-ring" :class="{ high: contextUsage.percent >= 75 }" tabindex="0" :aria-label="`上下文已用 ${contextUsage.percent}%`">
            <svg width="18" height="18" viewBox="0 0 18 18" aria-hidden="true">
              <circle cx="9" cy="9" r="7" fill="none" stroke="var(--border-strong)" stroke-width="2" />
              <circle cx="9" cy="9" r="7" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"
                :stroke-dasharray="`${ringLength * contextUsage.percent / 100} ${ringLength}`" transform="rotate(-90 9 9)" />
            </svg>
          </span>
        </el-tooltip>
        <span v-if="!shell.mobile" class="site-chip" :title="`${kase.site.name}（${kase.site.siteId}）`">
          <span class="dot" :class="{ online: siteOnline }" />{{ kase.site.name }}
        </span>
        <span v-if="kase.status === 'closed'" class="closed-label">
          已结案{{ kase.rating ? '：' + ratingText[kase.rating] : '' }}
        </span>
        <el-button v-else-if="!shell.mobile" text :disabled="running" @click="openClose">结案</el-button>
        <el-dropdown trigger="click" placement="bottom-end" @command="onMenu">
          <button class="icon-button" type="button" aria-label="更多" title="更多"><el-icon :size="16"><MoreFilled /></el-icon></button>
          <template #dropdown>
            <el-dropdown-menu>
              <div class="case-info">
                <div>#{{ kase.id }} · {{ kase.site.name }}（{{ kase.site.siteId }}）</div>
                <div>发起人 {{ kase.user }} · 现场版本 {{ kase.productVersion || '未上报' }}</div>
                <div>工具调用 {{ kase.toolCalls }} 次 · 用时 {{ formatSeconds(kase.agentSeconds) }}</div>
              </div>
              <el-dropdown-item v-if="kase.status === 'open'" command="close" divided :disabled="running">结案</el-dropdown-item>
              <el-dropdown-item command="new" :divided="kase.status !== 'open'">新建排查</el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </header>

      <div ref="scroller" class="scroller scroll-thin" @scroll="onScroll">
        <div class="thread">
          <template v-for="(t, i) in turns" :key="t.id">
            <MemoryNote v-if="t.learned" :head="t.learned.data.updated ? `根据真实根因更新了记忆 #${t.learned.data.id}` : '根据真实根因记住了一条经验'" :body="t.learned.data.content" />

            <div v-else-if="t.closed" class="closed-card">
              <div class="closed-head">
                <el-icon><CircleCheck /></el-icon>
                <span>{{ t.closed.data.note || '已结案' }}</span>
                <el-tag v-if="t.closed.data.rating" size="small" :type="ratingType[t.closed.data.rating]" effect="plain">
                  {{ ratingText[t.closed.data.rating] }}
                </el-tag>
                <span v-if="t.closed.data.failureReason" class="muted">原因：{{ t.closed.data.failureReason }}</span>
                <span class="muted closed-time" :title="formatTime(t.closed.time)">{{ hm(t.closed.time) }}</span>
              </div>
              <div v-if="t.closed.data.rootCause" class="root-cause">
                <span class="muted">真实根因</span>
                <p>{{ t.closed.data.rootCause }}</p>
              </div>
            </div>

            <template v-else>
              <!-- 变更执行完自动发起的验证轮不显示提问，接着上一轮的变更卡片往下看即可。 -->
              <div v-for="u in t.users.filter((x) => !x.data.changeId)" :key="u.id" class="msg user">
                <div class="user-col">
                  <div v-if="u.data.files?.length" class="user-files">
                    <a v-for="f in u.data.files" :key="f.id" class="user-file" :href="attachmentUrl(props.id, f.id)" target="_blank" :title="`下载 ${f.name}`">
                      <el-icon :size="18"><Document /></el-icon>
                      <span class="user-file-meta">
                        <span class="user-file-name">{{ f.name }}</span>
                        <span class="user-file-size">{{ formatSize(f.size) }}</span>
                      </span>
                    </a>
                  </div>
                  <div v-if="u.data.images?.length" class="user-images">
                    <el-image v-for="(img, k) in u.data.images" :key="img" :src="attachmentUrl(props.id, img)" fit="cover" lazy
                      :preview-src-list="u.data.images.map((x) => attachmentUrl(props.id, x))" :initial-index="k" preview-teleported hide-on-click-modal />
                  </div>
                  <div v-if="u.data.text || u.data.interject" class="user-bubble">
                    <span v-if="u.data.interject" class="interject-tag">插话</span>{{ u.data.text }}
                  </div>
                </div>
              </div>

              <div class="msg assistant" :class="{ last: i === lastAnswerIndex }">
                <div class="assistant-body">
                  <ToolSteps v-if="t.steps.length || isLive(i)" :steps="t.steps" :running="isLive(i)" :progress-text="progressText" />

                  <MarkdownView v-if="t.answer" :text="t.answer.data.text" />
                  <div v-if="t.error" class="error-box">
                    <el-icon><WarningFilled /></el-icon>
                    <span>{{ t.error.data.text }}</span>
                  </div>
                  <QuestionCard v-if="t.question" :question="t.question.data" :answered="isAnswered(i)"
                    :can-answer="kase.status === 'open'" :answer="(o) => postMessage(o)" />
                  <div v-if="!t.answer && !t.error && !t.question && !t.continued && !isLive(i)" class="muted">（本轮没有给出结论）</div>

                  <ChangeCard v-for="cid in t.changes" :key="cid" :change="changeLatest[cid]" :case-id="props.id"
                    :site-name="kase.site.name" :case-open="kase.status === 'open'" />

                  <MemoryNote v-for="m in t.memories" :key="m.id" :text="m.data.output" />

                  <div v-if="t.answer" class="msg-actions">
                    <el-tooltip content="复制回答（Markdown 原文）" placement="bottom">
                      <button type="button" class="icon-btn" @click="copy(t.answer.data.text)"><el-icon><CopyDocument /></el-icon></button>
                    </el-tooltip>
                    <span class="msg-time" :title="formatTime(t.answer.time)">{{ hm(t.answer.time) }}</span>
                  </div>
                </div>
              </div>
            </template>
          </template>
        </div>
      </div>

      <footer class="chat-foot">
        <div class="foot-inner">
          <!-- agent 回答期间发的消息：排队的等它答完再发，插话的等它当前这一步做完插进去（docs/adr/0016） -->
          <div v-if="kase.status === 'open' && pending.length" class="pending">
            <div v-for="p in pending" :key="p.id" class="pending-item">
              <span class="pending-tag" :class="p.mode" :title="p.mode === 'interject' ? '当前步骤完成后送达' : '答完后发送'">
                {{ p.mode === 'interject' ? '插话' : '排队' }}<span class="pending-tag-detail">{{ p.mode === 'interject' ? ' · 当前步骤完成后送达' : ' · 答完后发送' }}</span>
              </span>
              <span class="pending-text" :title="p.text">
                <span v-if="p.images?.length" class="pending-images">[图片 ×{{ p.images.length }}]</span>
                <span v-if="p.files?.length" class="pending-images">[文件 ×{{ p.files.length }}]</span>{{ p.text }}
              </span>
              <button v-if="p.mode === 'queue'" type="button" class="pending-btn" title="不等答完，插进当前这一轮" @click="interjectPending(p)">插话</button>
              <button type="button" class="pending-btn" title="撤回到输入框" @click="withdrawPending(p)">撤回</button>
            </div>
          </div>
          <!-- 这个 case 里允许不再询问的命令类别（docs/adr/0018），可以随时撤销 -->
          <div v-if="kase.status === 'open' && grants.length" class="grants">
            <span class="muted">不再询问：</span>
            <span v-for="g in grants" :key="g.kind" class="grant-chip" :title="`${g.by} 允许的，点 × 撤销后又要逐条确认`">
              <code>{{ g.kind }}</code>
              <button type="button" class="grant-x" aria-label="撤销" @click="revokeGrant(g)">×</button>
            </span>
          </div>
          <Composer v-if="kase.status === 'open'" ref="composer" v-model="text" v-model:attachments="attachments" :running="running" :sending="sending"
            :allow-images="siteImageInput" :allow-files="siteFileInput" placeholder="继续追问或补充现象" @send="send" @stop="cancel" />
          <div v-else class="closed-notice">
            <span>这个排查已结案，不能继续追问。</span>
            <el-button type="primary" link @click="router.push('/cases')">新建排查</el-button>
          </div>
        </div>
      </footer>
    </template>

    <el-dialog v-model="closing.visible" title="结案" :width="shell.mobile ? '92%' : '520px'" align-center>
      <el-form label-position="top" @submit.prevent>
        <el-form-item label="agent 的结论对不对？" required>
          <el-radio-group v-model="closing.rating">
            <el-radio-button value="correct">答对</el-radio-button>
            <el-radio-button value="partial">部分对</el-radio-button>
            <el-radio-button value="wrong">答错</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item v-if="needsReason" label="没答对的主要原因" required>
          <el-select v-model="closing.failureReason" placeholder="选择原因" style="width: 100%">
            <el-option v-for="r in failureReasons" :key="r" :label="r" :value="r" />
          </el-select>
        </el-form-item>
        <el-form-item label="真实根因" :required="needsReason">
          <el-input v-model="closing.rootCause" type="textarea" :rows="3"
            :placeholder="needsReason ? '没答对时必填：实际原因是什么，用于评估和补知识' : '建议填写，用于评估准确率'" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="closing.visible = false">取消</el-button>
        <el-button type="primary" :loading="closing.loading" @click="submitClose">结案</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { CircleCheck, CopyDocument, Document, MoreFilled, WarningFilled } from '@element-plus/icons-vue'
import { api, formatSeconds, formatTime, ratingText, ratingType } from '../api'
import { caseStore, loadCases } from '../caseStore'
import { copyText } from '../markdown'
import { attachmentBody, attachmentUrl, fileAttachment, formatSize, imageAttachment } from '../attachments'
import Composer from '../components/Composer.vue'
import MarkdownView from '../components/MarkdownView.vue'
import ToolSteps from '../components/ToolSteps.vue'
import ChangeCard from '../components/ChangeCard.vue'
import QuestionCard from '../components/QuestionCard.vue'
import MemoryNote from '../components/MemoryNote.vue'
import SidebarToggle from '../components/SidebarToggle.vue'
import { shell } from '../shell'

const props = defineProps({ id: String })
const router = useRouter()
const kase = ref(null)
const events = ref([])
const running = ref(false)
/** agent 回答期间发的、还没交给它的消息（服务端推送）。 */
const pending = ref([])
/** 这个 case 里允许不再询问的命令类别（服务端推送）。 */
const grants = ref([])
const text = ref('')
/** 输入框里待发送的图片和文件（docs/adr/0020）。 */
const attachments = ref([])
const sending = ref(false)
const failureReasons = ref([])
const closing = reactive({ visible: false, rating: '', failureReason: '', rootCause: '', loading: false })
// 上下文用量：取最近一次带用量的事件（每次调用模型后更新，模型返回的真实 token 数）。
const ringLength = 2 * Math.PI * 7
const contextUsage = computed(() => {
  for (let i = events.value.length - 1; i >= 0; i--) {
    const c = events.value[i].data?.context
    if (c?.window) return { ...c, percent: Math.min(100, Math.round((c.used / c.window) * 100)) }
  }
  return null
})
/** 回答下方只显示到分钟；完整时间放在悬停提示里。今天以外的加上日期。 */
function hm(iso) {
  const d = new Date(iso)
  const time = d.toLocaleTimeString('zh-CN', { hour12: false, hour: '2-digit', minute: '2-digit' })
  return d.toDateString() === new Date().toDateString() ? time : `${d.getMonth() + 1}月${d.getDate()}日 ${time}`
}
const kTokens = (n) => (n >= 1000 ? `${Math.round(n / 1000)}k` : String(n))

// 执行器是否在线看站点列表（侧栏加载时会取，定时刷新）。
const siteOnline = computed(() => !!caseStore.sites.find((s) => s.id === kase.value?.site.id)?.online)
// 站点用的模型能不能看图，决定输入框能不能附图。
const siteImageInput = computed(() => !!caseStore.sites.find((s) => s.id === kase.value?.site.id)?.imageInput)
const siteFileInput = computed(() => !!caseStore.sites.find((s) => s.id === kase.value?.site.id)?.fileInput)
const needsReason = computed(() => closing.rating && closing.rating !== 'correct')
const scroller = ref(null)
const composer = ref(null)
let stickToBottom = true
let source = null

/** 每个变更请求的最新状态（提出、确认、执行结果各记一条事件，取最后一条）。 */
const changeLatest = computed(() => {
  const latest = {}
  for (const e of events.value) if (e.kind === 'change') latest[e.data.id] = e.data
  return latest
})

/** 把事件流按「一次提问 → 若干工具调用 → 回答」分成轮次。变更卡片放在提出它的那一轮，之后的状态变化原地更新。 */
const turns = computed(() => {
  const out = []
  const placed = new Set()
  let cur = null
  for (const e of events.value) {
    if (e.kind === 'progress' || e.kind === 'title') continue
    if (e.kind === 'change' && placed.has(e.data.id)) continue
    if (e.kind === 'memory') {
      // 结案后从真实根因提炼出的记忆，跟在结案记录后面显示。
      out.push({ id: e.id, learned: e })
      cur = null
      continue
    }
    if (e.kind === 'closed') {
      out.push({ id: e.id, closed: e })
      cur = null
      continue
    }
    if (e.kind === 'user') {
      // 排队的几条消息一起发出时是连着的几条 user 事件，放在同一轮里。
      const empty = cur && !cur.steps.length && !cur.answer && !cur.error && !cur.question && !cur.changes.length && !cur.memories.length
      if (cur && empty && cur.users.length) {
        cur.users.push(e)
        continue
      }
      // 插话：上一段没有结论是正常的，agent 接着在新的一段里回答。
      if (cur && e.data.interject) cur.continued = true
    }
    if (e.kind === 'user' || !cur) {
      cur = { id: e.id, users: e.kind === 'user' ? [e] : [], steps: [], memories: [], changes: [], answer: null, error: null, question: null, continued: false }
      out.push(cur)
      if (e.kind === 'user') continue
    }
    if (e.kind === 'change') {
      placed.add(e.data.id)
      cur.changes.push(e.data.id)
    }
    else if (e.kind === 'tool') {
      cur.steps.push(e)
      // memory_save 找到相近记忆时不保存（输出不以「已」开头），不显示成记忆提示。
      if (['memory_save', 'memory_update', 'memory_delete'].includes(e.data.name) && e.data.status === 'ok' && e.data.output?.startsWith('已')) cur.memories.push(e)
    }
    else if (e.kind === 'answer') cur.answer = e
    else if (e.kind === 'question') cur.question = e
    else if (e.kind === 'error') cur.error = e
  }
  return out
})

/** 最后一条有回答的轮次：它的复制和时间一直显示，其余的悬停才出现。 */
const lastAnswerIndex = computed(() => turns.value.findLastIndex((t) => t.answer))

const progressText = computed(() => {
  const last = events.value.filter((e) => e.kind !== 'title').pop()
  if (last?.kind === 'progress') return last.data.text
  if (last?.kind === 'tool') return '分析工具结果……'
  return '思考中……'
})

/** 正在进行的那一轮：排查中时的最后一轮。 */
function isLive(index) {
  const t = turns.value[index]
  return running.value && index === turns.value.length - 1 && !t.answer && !t.error && !t.question
}

/** agent 的提问后面已经有运维发的消息，就算回答过了（点选项和自己输入都一样）。 */
function isAnswered(index) {
  return turns.value.slice(index + 1).some((t) => t.users?.some((u) => !u.data.changeId))
}

function onScroll() {
  const el = scroller.value
  if (el) stickToBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 120
}

/**
 * 对话区高度变了（手机输入法弹出、收起，输入框变成多行，待发送消息增减）时，保持底边对齐：
 * 原来看到的最下面那段还在最下面，不会被键盘盖住、要往下翻才看得到。
 */
let lastHeight = 0
const resizeObserver = new ResizeObserver(() => {
  const el = scroller.value
  if (!el) return
  if (lastHeight) el.scrollTop += lastHeight - el.clientHeight
  lastHeight = el.clientHeight
})
watch(scroller, (el, old) => {
  if (old) resizeObserver.unobserve(old)
  lastHeight = 0
  if (el) resizeObserver.observe(el)
})

function scrollToBottom(force = false) {
  nextTick(() => {
    const el = scroller.value
    if (el && (force || stickToBottom)) el.scrollTo({ top: el.scrollHeight, behavior: force ? 'auto' : 'smooth' })
  })
}

function addEvent(e) {
  if (events.value.some((x) => x.id === e.id)) return
  events.value.push(e)
  if (e.kind === 'closed') reload()
  if (e.kind === 'title') setTitle(e.data.title)
  scrollToBottom()
}

/** 标题是建 case 后异步生成的，收到后同步更新头部和左侧列表，不用等列表定时刷新。 */
function setTitle(title) {
  if (kase.value) kase.value.title = title
  const item = caseStore.cases.find((c) => String(c.id) === String(props.id))
  if (item) item.title = title
}

async function reload() {
  const data = await api.get(`/api/cases/${props.id}`)
  kase.value = data.case
  running.value = data.case.running
  pending.value = data.case.pending || []
  grants.value = data.case.grants || []
  for (const e of data.events) addEvent(e)
}

function connect() {
  const last = events.value.length ? events.value[events.value.length - 1].id : 0
  source = new EventSource(`/api/cases/${props.id}/stream?after=${last}`)
  source.addEventListener('event', (msg) => addEvent(JSON.parse(msg.data)))
  source.addEventListener('state', async (msg) => {
    const wasRunning = running.value
    const state = JSON.parse(msg.data)
    running.value = state.running
    pending.value = state.pending || []
    grants.value = state.grants || []
    if (wasRunning && !running.value) {
      // 一轮结束后刷新统计（工具调用次数、用时）和左侧列表的状态。
      kase.value = (await api.get(`/api/cases/${props.id}`)).case
      loadCases({ silent: true }).catch(() => {})
      nextTick(() => composer.value?.focus())
    }
  })
}

/** agent 空闲时直接开始回答；正在回答时按 mode 排队（默认）或插话。 */
async function send(mode = 'queue') {
  if ((!text.value.trim() && !attachments.value.length) || sending.value) return
  if (await postMessage(text.value, mode, attachmentBody(attachments.value))) {
    text.value = ''
    attachments.value = []
  }
}

/** 发一条消息（输入框，或者点 agent 提问的选项）。成功返回 true。 */
async function postMessage(message, mode = 'queue', attached = {}) {
  if (sending.value) return false
  sending.value = true
  try {
    const res = await api.post(`/api/cases/${props.id}/messages`, { text: message, mode, ...attached })
    if (!res?.queued) running.value = true
    stickToBottom = true
    scrollToBottom()
    loadCases({ silent: true }).catch(() => {})
    return true
  } catch (e) {
    ElMessage.error(e.message)
    return false
  } finally {
    sending.value = false
  }
}

async function cancel() {
  try {
    // 停止时还没交给 agent 的消息退回输入框，方便改了再发。
    const res = await api.post(`/api/cases/${props.id}/cancel`)
    restoreToComposer(res?.withdrawn || [])
  } catch (e) {
    ElMessage.error(e.message)
  }
}

/** items：撤回的消息 [{ text, images, files }]。附件已经存在服务端，放回输入框时只带编号，重新发送不用再上传。 */
function restoreToComposer(items) {
  if (!items.length) return
  text.value = [...items.map((x) => x.text), text.value].filter((x) => x?.trim()).join('\n\n')
  const restored = [
    ...items.flatMap((x) => x.files || []).map((f) => fileAttachment({ value: f.id, name: f.name, size: f.size })),
    ...items.flatMap((x) => x.images || []).map((id) => imageAttachment(id, attachmentUrl(props.id, id))),
  ]
  attachments.value = [...restored, ...attachments.value]
  nextTick(() => composer.value?.focus())
}

async function withdrawPending(p) {
  try {
    const res = await api.del(`/api/cases/${props.id}/pending/${p.id}`)
    restoreToComposer([res])
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function revokeGrant(g) {
  try {
    await api.del(`/api/cases/${props.id}/grants/${encodeURIComponent(g.kind)}`)
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function interjectPending(p) {
  try {
    await api.post(`/api/cases/${props.id}/pending/${p.id}/interject`)
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function copy(textToCopy) {
  await copyText(textToCopy)
  ElMessage.success('已复制')
}

function onMenu(cmd) {
  if (cmd === 'close') openClose()
  else if (cmd === 'new') router.push('/cases')
}

function openClose() {
  Object.assign(closing, { visible: true, rating: '', failureReason: '', rootCause: '', loading: false })
}

async function submitClose() {
  if (!closing.rating) return ElMessage.warning('请选择评价')
  if (needsReason.value && !closing.failureReason) return ElMessage.warning('请选择没答对的原因')
  if (needsReason.value && !closing.rootCause.trim()) return ElMessage.warning('没答对时请填写真实根因')
  closing.loading = true
  try {
    await api.post(`/api/cases/${props.id}/close`, {
      rating: closing.rating,
      failureReason: needsReason.value ? closing.failureReason : null,
      rootCause: closing.rootCause,
    })
    closing.visible = false
    ElMessage.success('已结案')
    await reload()
    loadCases({ silent: true }).catch(() => {})
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    closing.loading = false
  }
}

onMounted(async () => {
  try {
    await reload()
    failureReasons.value = (await api.get('/api/meta')).failureReasons
    connect()
    scrollToBottom(true)
  } catch (e) {
    ElMessage.error(e.message)
  }
})

onBeforeUnmount(() => {
  source?.close()
  resizeObserver.disconnect()
})
</script>

<style scoped>
.chat {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  background: var(--surface);
}
.chat-head {
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 52px;
  padding: 8px 12px 8px 20px;
  border-bottom: 1px solid var(--border);
}
.title-text {
  flex: 1;
  min-width: 0;
  font-size: 15px;
  font-weight: 500;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.ctx-ring {
  display: inline-flex;
  color: var(--text-secondary);
  cursor: default;
  outline: none;
}
.ctx-ring.high {
  color: var(--el-color-warning);
}
.ctx-tip {
  line-height: 1.7;
  text-align: center;
}
.ctx-tip-title {
  color: var(--el-text-color-placeholder);
}
.site-chip {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  max-width: 200px;
  padding: 2px 10px;
  border: 1px solid var(--border);
  border-radius: 999px;
  font-size: 13px;
  color: var(--text-secondary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--text-muted);
  flex-shrink: 0;
}
.dot.online {
  background: var(--online);
}
.closed-label {
  font-size: 13px;
  color: var(--text-muted);
  white-space: nowrap;
}
.case-info {
  padding: 6px 16px 8px;
  font-size: 13px;
  line-height: 1.8;
  color: var(--text-muted);
  max-width: 320px;
}
.scroller {
  flex: 1;
  overflow-y: auto;
  min-height: 0;
}
.thread {
  max-width: 768px;
  margin: 0 auto;
  padding: 24px 24px 32px;
  display: flex;
  flex-direction: column;
  gap: 24px;
}
.msg.user {
  display: flex;
  justify-content: flex-end;
}
.user-col {
  max-width: 80%;
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  gap: 6px;
}
.user-images {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 6px;
}
.user-images .el-image {
  width: 120px;
  height: 120px;
  border-radius: 12px;
  border: 1px solid var(--border);
  cursor: zoom-in;
}
.user-files {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  gap: 6px;
}
.user-file {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  max-width: 260px;
  padding: 8px 12px;
  border: 1px solid var(--border);
  border-radius: 12px;
  color: var(--text-secondary);
  text-decoration: none;
  background: var(--surface);
}
.user-file:hover {
  background: var(--hover);
}
.user-file-meta {
  display: flex;
  flex-direction: column;
  min-width: 0;
  line-height: 1.4;
}
.user-file-name {
  color: var(--text);
  font-size: 13px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.user-file-size {
  font-size: 12px;
  color: var(--text-muted);
}
.pending-images {
  margin-right: 4px;
  color: var(--text-muted);
}
.user-bubble {
  max-width: 100%;
  background: var(--user-bubble);
  padding: 10px 16px;
  border-radius: 18px;
  white-space: pre-wrap;
  word-break: break-word;
  line-height: 1.7;
  font-size: var(--fs-body);
}
.msg.assistant {
  display: flex;
}
.assistant-body {
  flex: 1;
  min-width: 0;
  padding-top: 4px;
}
.error-box {
  display: flex;
  gap: 8px;
  align-items: flex-start;
  padding: 10px 14px;
  border-radius: 10px;
  background: var(--el-color-danger-light-9);
  color: var(--el-color-danger);
  font-size: 14px;
  line-height: 1.6;
}
.error-box .el-icon {
  margin-top: 3px;
}
/* 复制和时间平时隐藏，悬停到这条回答时才出现；最后一条一直显示；手机上没有悬停，一直显示。占位保留，出现时不跳动。 */
.msg-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 8px 0 0 -4px;
  opacity: 0;
  transition: opacity 0.15s;
}
.msg.assistant:hover .msg-actions,
.msg.assistant.last .msg-actions,
.msg-actions:focus-within {
  opacity: 1;
}
@media (hover: none) {
  .msg-actions {
    opacity: 1;
  }
}
.msg-time {
  font-size: var(--fs-aux);
  color: var(--text-muted);
}
.icon-btn {
  border: none;
  background: transparent;
  color: var(--text-muted);
  padding: 4px;
  border-radius: 6px;
  cursor: pointer;
  display: inline-flex;
}
.icon-btn:hover {
  background: var(--hover);
  color: var(--text);
}
.closed-card {
  border: 1px solid var(--border);
  border-radius: 12px;
  padding: 12px 16px;
  background: var(--surface-muted);
}
.closed-head {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
  font-size: 14px;
}
.closed-head > .el-icon {
  color: var(--el-color-success);
}
.closed-time {
  margin-left: auto;
  font-size: 13px;
}
.root-cause {
  margin-top: 8px;
}
.root-cause p {
  margin: 4px 0 0;
  white-space: pre-wrap;
  line-height: 1.7;
}
.chat-foot {
  padding: 0 24px 12px;
  background: var(--surface);
}
.foot-inner {
  max-width: 768px;
  margin: 0 auto;
}
.closed-notice {
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 4px;
  padding: 14px;
  border: 1px dashed var(--border-strong);
  border-radius: 16px;
  color: var(--text-secondary);
  font-size: 14px;
}
.grants {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
  margin-bottom: 8px;
  font-size: var(--fs-aux);
}
.grant-chip {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  padding: 0 2px 0 8px;
  border: 1px solid var(--border);
  border-radius: 999px;
}
.grant-chip code {
  font-family: var(--mono);
  font-size: 12px;
}
.grant-x {
  width: 20px;
  height: 20px;
  border: none;
  border-radius: 50%;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
}
.grant-x:hover {
  background: var(--hover);
  color: var(--text);
}
.pending {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-bottom: 8px;
}
.pending-item {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 6px 8px 6px 12px;
  border: 1px dashed var(--border-strong);
  border-radius: 12px;
  font-size: var(--fs-ui);
}
.pending-tag {
  flex-shrink: 0;
  font-size: var(--fs-aux);
  color: var(--text-muted);
}
.pending-tag.interject {
  color: var(--el-color-warning);
}
.pending-text {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: var(--text);
}
.pending-btn {
  flex-shrink: 0;
  height: 24px;
  padding: 0 10px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: transparent;
  color: var(--text-secondary);
  font-size: 13px;
  cursor: pointer;
}
.pending-btn:hover {
  background: var(--hover);
}
.interject-tag {
  display: inline-block;
  margin-right: 6px;
  padding: 0 6px;
  border-radius: 6px;
  font-size: var(--fs-aux);
  line-height: 1.6;
  vertical-align: 1px;
  color: var(--el-color-warning);
  background: color-mix(in srgb, var(--el-color-warning) 14%, transparent);
}
@media (max-width: 768px) {
  .chat-head {
    min-height: 48px;
    padding: 6px 8px;
  }
  .title-text {
    text-align: center;
  }
  .thread {
    padding: 16px 16px 24px;
  }
  .chat-foot {
    padding: 0 12px 10px;
  }
  .user-col {
    max-width: 90%;
  }
  .user-images .el-image {
    width: 88px;
    height: 88px;
  }
  /* 底部（待发送、不再询问、输入框）尽量紧凑，键盘弹出后还能看到对话。 */
  .pending-tag-detail {
    display: none;
  }
  .pending-item {
    padding: 4px 6px 4px 10px;
    gap: 6px;
  }
}
</style>
