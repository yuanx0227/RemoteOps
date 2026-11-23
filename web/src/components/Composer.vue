<template>
  <div class="composer" :class="{ focused, disabled }">
    <textarea ref="input" v-model="model" class="input scroll-thin" rows="1" :placeholder="placeholder" :disabled="disabled"
      @keydown="onKeydown" @input="resize" @focus="focused = true" @blur="focused = false" />
    <div class="bar">
      <div class="left"><slot name="left" /></div>
      <span class="hint">Enter 发送，Shift + Enter 换行</span>
      <el-tooltip v-if="running" content="停止排查" placement="top">
        <button class="action stop" type="button" @click="emit('stop')">
          <span class="stop-square" />
        </button>
      </el-tooltip>
      <button v-else class="action send" type="button" :disabled="!canSend" @click="submit">
        <el-icon :size="16"><Top /></el-icon>
      </button>
    </div>
  </div>
</template>

<script setup>
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { Top } from '@element-plus/icons-vue'

const model = defineModel({ type: String, default: '' })
const props = defineProps({
  placeholder: { type: String, default: '' },
  running: Boolean,
  disabled: Boolean,
  sending: Boolean,
  autofocus: Boolean,
})
const emit = defineEmits(['send', 'stop'])
const input = ref(null)
const focused = ref(false)
const canSend = computed(() => !props.disabled && !props.sending && model.value.trim().length > 0)

function onKeydown(e) {
  // 输入法组字时按 Enter 是选词，不能当成发送。
  if (e.key !== 'Enter' || e.shiftKey || e.isComposing || e.keyCode === 229) return
  e.preventDefault()
  if (!props.running) submit()
}

function submit() {
  if (canSend.value) emit('send')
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
  border: 1px solid var(--border-strong);
  border-radius: 16px;
  background: var(--surface);
  padding: 12px 12px 8px 16px;
  box-shadow: 0 2px 12px rgba(0, 0, 0, 0.04);
  transition: border-color 0.15s, box-shadow 0.15s;
}
.composer.focused {
  border-color: var(--el-color-primary-light-3);
  box-shadow: 0 2px 16px rgba(64, 158, 255, 0.12);
}
.input {
  display: block;
  width: 100%;
  border: none;
  outline: none;
  resize: none;
  background: transparent;
  font: inherit;
  font-size: 15px;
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
.hint {
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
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
  background: var(--el-color-primary);
  color: #fff;
}
.action.send:disabled {
  background: var(--border-strong);
  cursor: not-allowed;
}
.action.stop {
  background: var(--text);
}
.stop-square {
  width: 10px;
  height: 10px;
  border-radius: 2px;
  background: #fff;
}
@media (max-width: 640px) {
  .hint {
    display: none;
  }
}
</style>
