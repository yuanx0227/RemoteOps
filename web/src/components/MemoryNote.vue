<template>
  <!-- 记忆变更默认收成一行（「已记住 #3」+ 内容预览），点开再看全文，免得一大段灰字压过结论。 -->
  <div class="memory-note" :class="{ open }">
    <button type="button" class="mn-row" :aria-expanded="open" @click="open = !open">
      <span class="mn-head">{{ parts.head }}</span>
      <span v-if="parts.body && !open" class="mn-preview">{{ parts.body }}</span>
      <el-icon class="mn-chevron"><ArrowRight /></el-icon>
    </button>
    <div v-if="open" class="mn-body">
      <p v-if="parts.body">{{ parts.body }}</p>
      <router-link to="/memories" class="mn-link">管理记忆</router-link>
    </div>
  </div>
</template>

<script setup>
import { computed, ref } from 'vue'
import { ArrowRight } from '@element-plus/icons-vue'

const props = defineProps({
  /** 记忆工具的输出，形如「已记住 #3（仅站点 测试）：内容」；或直接给 head / body。 */
  text: { type: String, default: '' },
  head: { type: String, default: '' },
  body: { type: String, default: '' },
})

const open = ref(false)

const parts = computed(() => {
  if (props.head) return { head: props.head, body: props.body }
  const m = props.text.match(/^(已\S+ #\d+(?:（[^）]*）)?)：([\s\S]*)$/)
  return m ? { head: m[1], body: m[2].trim() } : { head: props.text, body: '' }
})
</script>

<style scoped>
.memory-note {
  margin-top: 10px;
  font-size: var(--fs-ui);
}
.mn-row {
  display: flex;
  align-items: center;
  gap: 8px;
  max-width: 100%;
  padding: 2px 0;
  border: none;
  background: transparent;
  font: inherit;
  color: var(--text-muted);
  cursor: pointer;
  text-align: left;
}
.mn-row:hover {
  color: var(--text-secondary);
}
.mn-head {
  flex-shrink: 0;
  white-space: nowrap;
}
.mn-preview {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.mn-chevron {
  flex-shrink: 0;
  transition: transform 0.15s;
}
.open .mn-chevron {
  transform: rotate(90deg);
}
.mn-body {
  margin-top: 4px;
  padding-left: 12px;
  border-left: 2px solid var(--border);
  color: var(--text-secondary);
  line-height: 1.7;
}
.mn-body p {
  margin: 0;
  white-space: pre-wrap;
  word-break: break-word;
}
.mn-link {
  display: inline-block;
  margin-top: 4px;
  font-size: var(--fs-aux);
  color: var(--text-muted);
}
.mn-link:hover {
  color: var(--text);
}
</style>
