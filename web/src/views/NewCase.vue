<template>
  <div class="new-case">
    <header class="mobile-head">
      <button class="menu-btn" type="button" @click="toggleSidebar?.()"><el-icon :size="18"><Menu /></el-icon></button>
      <span>新建排查</span>
    </header>

    <div class="center scroll-thin">
      <div class="hero">
        <h1>要排查什么问题？</h1>
        <p class="muted">把客户或现场的原话写进来就行，不需要额外提示。agent 会先在现场只读取证，再给出原因、证据和处理方案。</p>

        <div class="site-row">
          <span class="site-label">站点</span>
          <el-select v-model="siteId" placeholder="选择要排查的站点" filterable class="site-select">
            <el-option v-for="s in caseStore.sites" :key="s.id" :label="s.name" :value="s.id">
              <div class="site-option">
                <span class="dot" :class="{ online: s.online }" />
                <span class="site-name">{{ s.name }}</span>
                <span class="muted">{{ s.online ? '执行器在线' : '执行器离线' }}{{ s.hasRepo ? ' · 可读源码' : '' }}</span>
              </div>
            </el-option>
          </el-select>
          <span v-if="selectedSite" class="site-status" :class="{ online: selectedSite.online }">
            <span class="dot" :class="{ online: selectedSite.online }" />
            {{ selectedSite.online ? '执行器在线' : '执行器离线，只能读源码和知识库' }}
          </span>
        </div>

        <Composer v-model="question" :sending="sending" autofocus
          placeholder="例如：2号线好几个温湿度传感器数据不刷新了" @send="submit" />

        <div class="examples">
          <button v-for="ex in examples" :key="ex.text" type="button" class="example" @click="useExample(ex.text)">
            <span class="example-kind">{{ ex.kind }}</span>
            <span class="example-text">{{ ex.text }}</span>
          </button>
        </div>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, inject, onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { Menu } from '@element-plus/icons-vue'
import { api } from '../api'
import { caseStore, loadCases, loadSites } from '../caseStore'
import Composer from '../components/Composer.vue'

const router = useRouter()
const toggleSidebar = inject('toggleSidebar', null)
const siteId = ref(null)
const question = ref('')
const sending = ref(false)
const selectedSite = computed(() => caseStore.sites.find((s) => s.id === siteId.value))

// 对应 agent 要回答的五类问题。
const examples = [
  { kind: '数据不采集', text: '2号线好几个温湿度传感器数据不刷新了' },
  { kind: '报错含义', text: '采集程序日志里一直报 E1023，是什么意思' },
  { kind: '流程卡住', text: '过磅流程卡在回皮这一步，走不下去' },
  { kind: '结果不对', text: '今天的日产量统计比实际少了一截' },
  { kind: '配置位置', text: '采集周期在哪里改？想从 5 秒改成 1 秒' },
]

function useExample(t) {
  question.value = t
}

async function submit() {
  if (!siteId.value) return ElMessage.warning('请先选择站点')
  if (!question.value.trim()) return
  sending.value = true
  try {
    const { id } = await api.post('/api/cases', { siteId: siteId.value, question: question.value })
    question.value = ''
    loadCases({ silent: true }).catch(() => {})
    router.push(`/cases/${id}`)
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    sending.value = false
  }
}

onMounted(async () => {
  try {
    const sites = caseStore.sites.length ? caseStore.sites : await loadSites()
    // 只有一个站点时直接选上；有多个时优先选在线的那一个（如果只有一个在线）。
    if (sites.length === 1) siteId.value = sites[0].id
    else if (sites.filter((s) => s.online).length === 1) siteId.value = sites.find((s) => s.online).id
  } catch (e) {
    ElMessage.error(e.message)
  }
})
</script>

<style scoped>
.new-case {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  background: var(--surface);
}
.mobile-head {
  display: none;
}
.center {
  flex: 1;
  overflow-y: auto;
  display: flex;
  min-height: 0;
}
.hero {
  width: 100%;
  max-width: 760px;
  margin: auto;
  padding: 32px 24px 48px;
}
.hero h1 {
  font-size: 28px;
  font-weight: 600;
  margin: 0 0 8px;
  text-align: center;
}
.hero > .muted {
  text-align: center;
  margin: 0 0 28px;
  line-height: 1.7;
}
.site-row {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-bottom: 12px;
  flex-wrap: wrap;
}
.site-label {
  font-size: 14px;
  color: var(--text-secondary);
}
.site-select {
  width: 240px;
}
.site-status {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--text-muted);
}
.site-status.online {
  color: var(--el-color-success);
}
.site-option {
  display: flex;
  align-items: center;
  gap: 8px;
}
.site-name {
  flex: 1;
}
.dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--border-strong);
  flex-shrink: 0;
}
.dot.online {
  background: var(--el-color-success);
}
.examples {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(220px, 1fr));
  gap: 10px;
  margin-top: 20px;
}
.example {
  display: flex;
  flex-direction: column;
  gap: 4px;
  text-align: left;
  padding: 10px 14px;
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--surface);
  cursor: pointer;
  font: inherit;
  transition: background 0.15s, border-color 0.15s;
}
.example:hover {
  background: var(--surface-muted);
  border-color: var(--border-strong);
}
.example-kind {
  font-size: 12px;
  color: var(--text-muted);
}
.example-text {
  font-size: 14px;
  color: var(--text);
  line-height: 1.5;
}

@media (max-width: 768px) {
  .mobile-head {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--border);
    font-weight: 600;
  }
  .menu-btn {
    border: none;
    background: transparent;
    padding: 4px;
    cursor: pointer;
    color: var(--text-secondary);
    display: inline-flex;
  }
  .hero {
    padding: 24px 16px 32px;
  }
  .hero h1 {
    font-size: 22px;
  }
  .site-select {
    flex: 1;
    width: auto;
  }
}
</style>
