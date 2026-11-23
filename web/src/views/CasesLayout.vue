<template>
  <div class="workspace">
    <aside class="sidebar" :class="{ open: sidebarOpen }">
      <div class="sidebar-top">
        <button class="new-case" @click="goNew">
          <el-icon><EditPen /></el-icon>
          <span>新建排查</span>
        </button>
        <div class="filters">
          <el-radio-group v-model="caseStore.filter.status" size="small" @change="reload">
            <el-radio-button value="">全部</el-radio-button>
            <el-radio-button value="open">进行中</el-radio-button>
            <el-radio-button value="closed">已结案</el-radio-button>
          </el-radio-group>
          <div class="filter-row">
            <el-select v-model="caseStore.filter.siteId" placeholder="全部站点" clearable size="small" @change="reload">
              <el-option v-for="s in caseStore.sites" :key="s.id" :label="s.name" :value="s.id" />
            </el-select>
            <el-checkbox v-model="caseStore.filter.mine" size="small" @change="reload">只看我的</el-checkbox>
          </div>
        </div>
      </div>

      <div class="case-list scroll-thin" v-loading="caseStore.loading && caseStore.cases.length === 0">
        <template v-for="g in groups" :key="g.label">
          <div class="group-label">{{ g.label }}</div>
          <router-link v-for="c in g.items" :key="c.id" :to="`/cases/${c.id}`" class="case-item"
            :class="{ active: String(c.id) === route.params.id }" @click="sidebarOpen = false">
            <span class="status-dot" :class="statusClass(c)" :title="statusText(c)" />
            <span class="case-text">
              <span class="case-title">{{ c.title }}</span>
              <span class="case-meta">{{ c.site.name }} · #{{ c.id }}{{ c.user ? ' · ' + c.user : '' }}</span>
            </span>
          </router-link>
        </template>
        <div v-if="!caseStore.loading && caseStore.cases.length === 0" class="empty muted">还没有排查记录</div>
      </div>
    </aside>

    <div v-if="sidebarOpen" class="backdrop" @click="sidebarOpen = false" />

    <section class="content">
      <router-view v-slot="{ Component, route: r }">
        <component :is="Component" :key="r.params.id || 'new'" />
      </router-view>
    </section>
  </div>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, provide, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { EditPen } from '@element-plus/icons-vue'
import { caseStore, groupByDate, loadCases, loadSites } from '../caseStore'
import { ratingText } from '../api'

const route = useRoute()
const router = useRouter()
const sidebarOpen = ref(false)
const groups = computed(() => groupByDate(caseStore.cases))
let timer = null

// 窄屏时侧边栏收起，由对话页顶部的按钮打开。
provide('toggleSidebar', () => (sidebarOpen.value = !sidebarOpen.value))

function statusClass(c) {
  if (c.running) return 'running'
  if (c.status === 'open') return 'open'
  return c.rating || 'closed'
}

function statusText(c) {
  if (c.running) return '排查中'
  if (c.status === 'open') return '进行中'
  return c.rating ? `已结案：${ratingText[c.rating]}` : '已结案'
}

function goNew() {
  sidebarOpen.value = false
  router.push('/cases')
}

async function reload() {
  try {
    await loadCases()
  } catch (e) {
    ElMessage.error(e.message)
  }
}

onMounted(async () => {
  loadSites().catch(() => {})
  await reload()
  // 列表里的「排查中」状态靠定时刷新；当前打开的 case 有自己的实时推送。
  timer = setInterval(() => loadCases({ silent: true }).catch(() => {}), 15000)
})

onBeforeUnmount(() => clearInterval(timer))
</script>

<style scoped>
.workspace {
  display: flex;
  height: 100%;
  min-height: 0;
  background: var(--surface);
}
.sidebar {
  width: 280px;
  flex-shrink: 0;
  display: flex;
  flex-direction: column;
  background: var(--sidebar-bg);
  border-right: 1px solid var(--border);
  min-height: 0;
}
.sidebar-top {
  padding: 12px 12px 8px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.new-case {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  padding: 9px 12px;
  border: 1px solid var(--border);
  border-radius: 10px;
  background: var(--surface);
  color: var(--text);
  font-size: 14px;
  cursor: pointer;
  transition: background 0.15s, border-color 0.15s;
}
.new-case:hover {
  background: var(--hover);
  border-color: var(--border-strong);
}
.filters {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.filters :deep(.el-radio-group) {
  display: flex;
}
.filters :deep(.el-radio-button) {
  flex: 1;
}
.filters :deep(.el-radio-button__inner) {
  width: 100%;
}
.filter-row {
  display: flex;
  align-items: center;
  gap: 8px;
}
.filter-row .el-select {
  flex: 1;
  min-width: 0;
}
.case-list {
  flex: 1;
  overflow-y: auto;
  padding: 4px 8px 16px;
  min-height: 0;
}
.group-label {
  font-size: 12px;
  color: var(--text-muted);
  padding: 12px 8px 4px;
}
.case-item {
  display: flex;
  align-items: flex-start;
  gap: 10px;
  padding: 8px 10px;
  border-radius: 8px;
  color: var(--text);
  text-decoration: none;
  transition: background 0.12s;
}
.case-item:hover {
  background: var(--hover);
}
.case-item.active {
  background: var(--active);
}
.case-text {
  display: flex;
  flex-direction: column;
  min-width: 0;
  gap: 2px;
}
.case-title {
  font-size: 14px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.case-meta {
  font-size: 12px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.status-dot {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  margin-top: 7px;
  flex-shrink: 0;
  background: var(--border-strong);
}
.status-dot.running {
  background: var(--el-color-primary);
  animation: pulse 1.2s ease-in-out infinite;
}
.status-dot.open {
  background: var(--el-color-primary-light-5);
}
.status-dot.correct {
  background: var(--el-color-success);
}
.status-dot.partial {
  background: var(--el-color-warning);
}
.status-dot.wrong {
  background: var(--el-color-danger);
}
@keyframes pulse {
  0%, 100% { opacity: 1; transform: scale(1); }
  50% { opacity: 0.4; transform: scale(0.8); }
}
.empty {
  text-align: center;
  padding: 32px 0;
}
.content {
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.backdrop {
  display: none;
}

@media (max-width: 768px) {
  .sidebar {
    position: fixed;
    top: var(--header-height);
    bottom: 0;
    left: 0;
    z-index: 20;
    transform: translateX(-100%);
    transition: transform 0.2s;
    box-shadow: 0 0 24px rgba(0, 0, 0, 0.12);
  }
  .sidebar.open {
    transform: none;
  }
  .backdrop {
    display: block;
    position: fixed;
    inset: var(--header-height) 0 0 0;
    background: rgba(0, 0, 0, 0.25);
    z-index: 19;
  }
}
</style>
