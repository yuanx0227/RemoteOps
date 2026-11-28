<template>
  <div class="composer" :class="{ focused, disabled, dragging }"
    @dragover="onDragOver" @dragleave="dragging = false" @drop="onDrop">
    <!-- 附件（docs/adr/0020）：粘贴、拖进来或点按钮选择。图片显示缩略图，文件显示卡片 -->
    <div v-if="attachments.length" class="thumbs">
      <div v-for="(a, i) in attachments" :key="a.key" class="thumb" :class="a.kind">
        <el-image v-if="a.kind === 'image'" :src="a.src" fit="cover" :preview-src-list="imageSrcs" :initial-index="imageSrcs.indexOf(a.src)"
          preview-teleported hide-on-click-modal />
        <div v-else class="file-card" :title="a.name">
          <el-icon v-if="a.uploading" class="is-loading" :size="18"><Loading /></el-icon>
          <el-icon v-else :size="18"><Document /></el-icon>
          <div class="file-meta">
            <span class="file-name">{{ a.name }}</span>
            <span class="file-size">{{ a.uploading ? '上传中…' : formatSize(a.size) }}</span>
          </div>
        </div>
        <button type="button" class="thumb-x" aria-label="移除附件" title="移除" @click="removeAttachment(a.key)">
          <el-icon :size="10"><Close /></el-icon>
        </button>
      </div>
    </div>
    <textarea ref="input" v-model="model" class="input scroll-thin" rows="1" :placeholder="placeholder" :disabled="disabled"
      @keydown="onKeydown" @input="resize" @focus="focused = true" @blur="focused = false" @paste="onPaste" />
    <div class="bar">
      <div class="left">
        <template v-if="allowImages || allowFiles">
          <button type="button" class="attach" aria-label="添加附件" :disabled="disabled" @click="fileInput?.click()">
            <el-icon :size="16"><Paperclip /></el-icon>
          </button>
          <input ref="fileInput" type="file" :accept="acceptAttr({ images: allowImages, files: allowFiles })" multiple hidden @change="onPick" />
        </template>
        <slot name="left" />
      </div>
      <!-- agent 正在回答时：Enter 排队，等它答完再发；Ctrl + Enter 插话，插进当前这一轮（docs/adr/0016） -->
      <template v-if="running && canSend">
        <span class="queue-hint">Enter 排队 · {{ modKey }} + Enter 插话</span>
        <button class="action-text" type="button" title="插进当前这一轮，agent 下一步就会看到" @click="submit('interject')">插话</button>
        <button class="action send" type="button" title="排队：agent 答完后发送（Enter）" aria-label="排队发送" @click="submit('queue')">
          <svg class="send-arrow" viewBox="0 0 16 16" aria-hidden="true"><path d="M8 13V3M3.5 7.5 8 3l4.5 4.5" /></svg>
        </button>
      </template>
      <el-tooltip v-if="running" content="停止排查" placement="top">
        <button class="action stop" type="button" @click="emit('stop')">
          <span class="stop-square" />
        </button>
      </el-tooltip>
      <button v-else class="action send" type="button" :disabled="!canSend" title="发送（Enter），Shift + Enter 换行" aria-label="发送" @click="submit()">
        <svg class="send-arrow" viewBox="0 0 16 16" aria-hidden="true"><path d="M8 13V3M3.5 7.5 8 3l4.5 4.5" /></svg>
      </button>
    </div>
  </div>
</template>

<script setup>
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { Close, Document, Loading, Paperclip } from '@element-plus/icons-vue'
import {
  MAX_FILES, MAX_IMAGES, acceptAttr, fileAttachment, formatSize, imageFromFile, isImageFile, isSupportedFile, uploadFile,
} from '../attachments'

const model = defineModel({ type: String, default: '' })
/** 附件，元素见 attachments.js 的 imageAttachment() / fileAttachment()。 */
const attachments = defineModel('attachments', { type: Array, default: () => [] })
const props = defineProps({
  placeholder: { type: String, default: '' },
  running: Boolean,
  disabled: Boolean,
  sending: Boolean,
  autofocus: Boolean,
  /** 当前站点的模型能看图时才允许附图。 */
  allowImages: Boolean,
  /** 当前站点的模型能读文件（DeepSeek Files API）时才允许附文件。 */
  allowFiles: Boolean,
})
const emit = defineEmits(['send', 'stop'])
const input = ref(null)
const fileInput = ref(null)
const focused = ref(false)
const dragging = ref(false)
const uploading = computed(() => attachments.value.some((a) => a.uploading))
const imageSrcs = computed(() => attachments.value.filter((a) => a.kind === 'image').map((a) => a.src))
const canSend = computed(() => !props.disabled && !props.sending && !uploading.value
  && (model.value.trim().length > 0 || attachments.value.length > 0))

const count = (kind) => attachments.value.filter((a) => a.kind === kind).length

function removeAttachment(key) {
  attachments.value = attachments.value.filter((a) => a.key !== key)
}

/** 把选中、粘贴、拖进来的文件加进附件：图片在本地处理，其他文件马上上传暂存。 */
async function addFiles(fileList) {
  const files = [...fileList]
  const images = files.filter(isImageFile)
  const docs = files.filter((f) => !isImageFile(f))
  if (images.length && !props.allowImages) ElMessage.warning('这个站点使用的模型不能看图，请用文字描述')
  if (docs.length && !props.allowFiles) ElMessage.warning('这个站点使用的模型不能读文件，请把需要的内容粘贴成文字')
  const unsupported = props.allowFiles ? docs.filter((f) => !isSupportedFile(f)) : []
  if (unsupported.length) ElMessage.warning(`不支持这种文件：${unsupported.map((f) => f.name).join('、')}`)

  if (props.allowImages) await addImages(images)
  if (props.allowFiles) addDocs(docs.filter(isSupportedFile))
}

async function addImages(images) {
  if (!images.length) return
  const room = MAX_IMAGES - count('image')
  if (images.length > room) ElMessage.warning(`一条消息最多附 ${MAX_IMAGES} 张图片，多出的没有添加`)
  for (const f of images.slice(0, Math.max(0, room))) {
    try {
      attachments.value = [...attachments.value, await imageFromFile(f)]
    } catch (e) {
      ElMessage.error(e.message)
    }
  }
}

function addDocs(docs) {
  if (!docs.length) return
  const room = MAX_FILES - count('file')
  if (docs.length > room) ElMessage.warning(`一条消息最多附 ${MAX_FILES} 个文件，多出的没有添加`)
  for (const f of docs.slice(0, Math.max(0, room))) {
    const a = fileAttachment({ name: f.name, size: f.size, uploading: true })
    attachments.value = [...attachments.value, a]
    uploadFile(f)
      .then((res) => replace(a.key, { value: res.token, name: res.name, size: res.size, uploading: false }))
      .catch((e) => {
        ElMessage.error(e.message)
        removeAttachment(a.key)
      })
  }
}

/** 上传完成时更新那一项；上传期间被移除了就什么也不做。 */
function replace(key, patch) {
  attachments.value = attachments.value.map((a) => (a.key === key ? { ...a, ...patch } : a))
}

function onPaste(e) {
  const files = [...(e.clipboardData?.files || [])]
  if (!files.length) return
  // 有文件时不让浏览器再把文件名之类的文字粘进输入框。
  e.preventDefault()
  addFiles(files)
}

function onDragOver(e) {
  if (!(props.allowImages || props.allowFiles) || props.disabled || ![...(e.dataTransfer?.types || [])].includes('Files')) return
  e.preventDefault()
  dragging.value = true
}

function onDrop(e) {
  dragging.value = false
  if (!(props.allowImages || props.allowFiles) || props.disabled || !e.dataTransfer?.files?.length) return
  e.preventDefault()
  addFiles(e.dataTransfer.files)
}

function onPick(e) {
  addFiles(e.target.files || [])
  e.target.value = ''
}
const modKey = /Mac|iPhone|iPad/.test(navigator.platform) ? '⌘' : 'Ctrl'

function onKeydown(e) {
  // 输入法组字时按 Enter 是选词，不能当成发送。
  if (e.key !== 'Enter' || e.shiftKey || e.isComposing || e.keyCode === 229) return
  e.preventDefault()
  // agent 正在回答时：Enter 排队，Ctrl / ⌘ + Enter 插话。
  submit(props.running && (e.ctrlKey || e.metaKey) ? 'interject' : 'queue')
}

/** mode 只在 agent 正在回答时有意义：queue 排队，interject 插话。 */
function submit(mode = 'queue') {
  if (canSend.value) emit('send', mode)
}

function resize() {
  const el = input.value
  if (!el) return
  el.style.height = 'auto'
  el.style.height = Math.min(el.scrollHeight, 240) + 'px'
}

watch(model, () => nextTick(resize))

onMounted(() => {
  resize()
  if (props.autofocus) input.value?.focus()
})

defineExpose({ focus: () => input.value?.focus() })
</script>

<style scoped>
.composer {
  border: 1px solid var(--border);
  border-radius: 20px;
  background: var(--surface);
  padding: 14px 10px 10px 18px;
  box-shadow: 0 1px 2px rgba(0, 0, 0, 0.03), 0 4px 20px rgba(0, 0, 0, 0.04);
  transition: border-color 0.15s;
}
.composer.focused {
  border-color: var(--border-strong);
}
.composer.dragging {
  border-color: var(--accent);
  border-style: dashed;
}
.thumbs {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-bottom: 10px;
}
.thumb {
  position: relative;
  width: 64px;
  height: 64px;
}
.thumb.file {
  width: auto;
  max-width: 220px;
}
.file-card {
  height: 64px;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 0 12px;
  border: 1px solid var(--border);
  border-radius: 10px;
  color: var(--text-secondary);
  box-sizing: border-box;
}
.file-meta {
  display: flex;
  flex-direction: column;
  min-width: 0;
  line-height: 1.4;
}
.file-name {
  color: var(--text);
  font-size: 13px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  max-width: 160px;
}
.file-size {
  font-size: 12px;
  color: var(--text-muted);
}
.thumb :deep(.el-image) {
  width: 64px;
  height: 64px;
  border-radius: 10px;
  border: 1px solid var(--border);
  display: block;
  cursor: zoom-in;
}
.thumb-x {
  position: absolute;
  top: -6px;
  right: -6px;
  width: 18px;
  height: 18px;
  border-radius: 50%;
  border: none;
  padding: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  background: var(--text);
  color: var(--surface);
  cursor: pointer;
}
.attach {
  width: 30px;
  height: 30px;
  border-radius: 50%;
  border: 1px solid var(--border);
  background: transparent;
  color: var(--text-secondary);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
}
/* Element Plus 的 Paperclip 图形本身偏右上（16px 下约右 0.2px、上 0.5px），挪回圆心。 */
.attach .el-icon svg {
  transform: translate(-0.2px, 0.5px);
}
.attach:hover:not(:disabled) {
  background: var(--hover);
  color: var(--text);
}
.attach:disabled {
  opacity: 0.4;
  cursor: default;
}
html.dark .composer {
  background: var(--surface-muted);
  box-shadow: none;
}
.input {
  display: block;
  width: 100%;
  border: none;
  outline: none;
  resize: none;
  background: transparent;
  font: inherit;
  font-size: var(--fs-body);
  line-height: 1.6;
  color: var(--text);
  max-height: 240px;
  overflow-y: auto;
  padding: 0;
}
.input::placeholder {
  color: var(--text-muted);
}
.bar {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
}
.left {
  flex: 1;
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.action {
  width: 32px;
  height: 32px;
  border-radius: 50%;
  border: none;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
  transition: background 0.15s, opacity 0.15s;
}
.action.send {
  background: var(--accent);
  color: var(--on-accent);
}
.send-arrow {
  width: 16px;
  height: 16px;
  fill: none;
  stroke: currentColor;
  stroke-width: 1.8;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.action.send:disabled {
  background: var(--border-strong);
  color: var(--surface);
  cursor: default;
}
.action.stop {
  background: var(--accent);
}
.queue-hint {
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
}
.action-text {
  height: 32px;
  padding: 0 12px;
  border: 1px solid var(--border-strong);
  border-radius: 999px;
  background: transparent;
  color: var(--text);
  font-size: 13px;
  cursor: pointer;
  flex-shrink: 0;
  white-space: nowrap;
}
.action-text:hover {
  background: var(--hover);
}
.stop-square {
  width: 10px;
  height: 10px;
  border-radius: 2px;
  background: var(--on-accent);
}
@media (max-width: 640px) {
  .queue-hint {
    display: none;
  }
}
</style>
