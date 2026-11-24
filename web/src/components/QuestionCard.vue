<template>
  <!-- agent 向运维提的问题（docs/adr/0017）：点选项直接回答，也可以在下面的输入框里自己写 -->
  <div class="question" :class="{ answered }">
    <div class="q-kicker">
      <el-icon><ChatDotRound /></el-icon>
      <span>{{ answered ? 'agent 问过你' : 'agent 在等你回答' }}</span>
    </div>
    <p class="q-text">{{ question.text }}</p>
    <p v-if="question.reason" class="q-reason">{{ question.reason }}</p>

    <div v-if="!answered && question.options?.length" class="q-options">
      <button v-for="o in question.options" :key="o" type="button" class="q-option" :disabled="!canAnswer || !!busy" @click="choose(o)">
        <el-icon v-if="busy === o" class="is-loading"><Loading /></el-icon>
        {{ o }}
      </button>
    </div>
    <div v-if="!answered" class="q-hint">{{ question.options?.length ? '都不是？直接在下面输入框里回答' : '在下面输入框里回答' }}</div>
  </div>
</template>

<script setup>
import { ref } from 'vue'
import { ChatDotRound, Loading } from '@element-plus/icons-vue'

const props = defineProps({
  question: { type: Object, required: true },
  /** 后面已经有运维的消息了，就算回答过。 */
  answered: Boolean,
  canAnswer: Boolean,
  /** 发送回答，返回 Promise。 */
  answer: { type: Function, required: true },
})

const busy = ref('')

async function choose(option) {
  busy.value = option
  try {
    await props.answer(option)
  } finally {
    busy.value = ''
  }
}
</script>

<style scoped>
.question {
  margin: 4px 0;
  padding: 14px 16px 12px;
  border: 1px solid var(--border-strong);
  border-radius: 14px;
  background: var(--surface-muted);
}
.question.answered {
  padding: 10px 14px;
  border-color: var(--border);
  background: transparent;
}
.q-kicker {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 13px;
  color: var(--text-secondary);
}
.answered .q-kicker {
  color: var(--text-muted);
}
.q-text {
  margin: 8px 0 0;
  font-size: var(--fs-body);
  font-weight: 600;
  line-height: 1.65;
  color: var(--text);
  white-space: pre-wrap;
  word-break: break-word;
}
.answered .q-text {
  margin-top: 4px;
  font-weight: 400;
  color: var(--text-secondary);
}
.q-reason {
  margin: 4px 0 0;
  font-size: 13px;
  line-height: 1.6;
  color: var(--text-muted);
  white-space: pre-wrap;
}
.q-options {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 12px;
}
.q-option {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 32px;
  padding: 4px 14px;
  border: 1px solid var(--border-strong);
  border-radius: 999px;
  background: var(--surface);
  color: var(--text);
  font: inherit;
  font-size: var(--fs-ui);
  text-align: left;
  cursor: pointer;
  transition: background 0.15s, border-color 0.15s;
}
.q-option:not(:disabled):hover {
  border-color: var(--accent);
  background: var(--hover);
}
.q-option:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
.q-hint {
  margin-top: 10px;
  font-size: var(--fs-aux);
  color: var(--text-muted);
}
</style>
