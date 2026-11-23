<template>
  <aside class="sidebar">
    <div class="brand-row">
      <router-link to="/cases" class="brand" @click="closeDrawer">RemoteOps</router-link>
      <button v-if="!shell.mobile" class="icon-button" type="button" aria-label="收起侧栏" title="收起侧栏" @click="toggleSidebar">
        <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true">
          <rect x="3.5" y="4.5" width="17" height="15" rx="2.5" /><path d="M9 4.5v15" />
        </svg>
      </button>
    </div>

    <nav class="top-items">
      <router-link to="/cases" class="row" :class="{ current: route.path === '/cases' }" @click="closeDrawer">
        <el-icon :size="16"><EditPen /></el-icon><span>新建排查</span>
      </router-link>
      <div class="row search">
        <el-icon :size="16"><Search /></el-icon>
        <input v-model="keyword" class="search-input" placeholder="搜索" aria-label="搜索排查记录" />
        <el-popover placement="bottom-end" :width="240" trigger="click">
          <template #reference>
            <button class="icon-button small" type="button" aria-label="筛选" title="筛选" :class="{ on: filtering }">
              <el-icon :size="15"><Operation /></el-icon>
            </button>
          </template>
          <div class="filter-panel">
            <el-radio-group v-model="caseStore.filter.status" size="small" @change="reload">
              <el-radio-button value="">全部</el-radio-button>
              <el-radio-button value="open">进行中</el-radio-button>
              <el-radio-button value="closed">已结案</el-radio-button>
            </el-radio-group>
            <el-select v-model="caseStore.filter.siteId" placeholder="全部站点" clearable size="small" @change="reload">
              <el-option v-for="s in caseStore.sites" :key="s.id" :label="s.name" :value="s.id" />
            </el-select>
            <el-checkbox v-model="caseStore.filter.mine" size="small" @change="reload">只看我发起的</el-checkbox>
          </div>
        </el-popover>
      </div>
    </nav>

    <div class="case-list scroll-thin" v-loading="caseStore.loading && caseStore.cases.length === 0">
      <template v-for="g in groups" :key="g.label">
        <div class="group-label">{{ g.label }}</div>
        <router-link v-for="c in g.items" :key="c.id" :to="`/cases/${c.id}`" class="row case"
          :class="{ current: String(c.id) === route.params.id, closed: c.status === 'closed' }"
          :title="`${c.title}\n${c.site.name} · #${c.id}${c.user ? ' · ' + c.user : ''}`" @click="closeDrawer">
          <span class="case-title">{{ c.title }}</span>
          <span v-if="c.running" class="spinner" aria-label="排查中" />
          <el-icon v-else-if="c.status === 'closed'" class="closed-mark" :size="13"><Check /></el-icon>
        </router-link>
      </template>
      <div v-if="!caseStore.loading && filtered.length === 0" class="empty">
        {{ keyword || filtering ? '没有符合条件的记录' : '还没有排查记录' }}
      </div>
    </div>

    <nav class="bottom-items">
      <router-link to="/memories" class="row" :class="{ current: route.path === '/memories' }" @click="closeDrawer">
        <el-icon :size="16"><Collection /></el-icon><span>记忆</span>
      </router-link>
      <router-link to="/evaluation" class="row" :class="{ current: route.path === '/evaluation' }" @click="closeDrawer">
        <el-icon :size="16"><DataAnalysis /></el-icon><span>评估</span>
      </router-link>
      <router-link v-if="session.user.isAdmin" to="/settings" class="row" :class="{ current: route.path.startsWith('/settings') }" @click="closeDrawer">
        <el-icon :size="16"><Setting /></el-icon><span>站点与账号</span>
      </router-link>
      <el-dropdown trigger="click" placement="top-start" @command="onCommand">
        <button class="row user" type="button">
          <span class="avatar">{{ (session.user.displayName || '?').slice(0, 1) }}</span>
          <span class="user-name">{{ session.user.displayName }}</span>
        </button>
        <template #dropdown>
          <el-dropdown-menu class="user-menu">
            <div class="theme-row"><ThemeSwitch /></div>
            <el-dropdown-item command="password" divided>修改密码</el-dropdown-item>
            <el-dropdown-item command="logout">退出登录</el-dropdown-item>
          </el-dropdown-menu>
        </template>
      </el-dropdown>
    </nav>

    <el-dialog v-model="pwd.visible" title="修改密码" :width="shell.mobile ? '92%' : '400px'" append-to-body>
      <el-form label-width="80px" @submit.prevent>
        <el-form-item label="原密码"><el-input v-model="pwd.old" type="password" show-password /></el-form-item>
        <el-form-item label="新密码"><el-input v-model="pwd.new1" type="password" show-password placeholder="至少 8 位" /></el-form-item>
        <el-form-item label="确认"><el-input v-model="pwd.new2" type="password" show-password /></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="pwd.visible = false">取消</el-button>
        <el-button type="primary" @click="changePassword">保存</el-button>
      </template>
    </el-dialog>
  </aside>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { Check, Collection, DataAnalysis, EditPen, Operation, Search, Setting } from '@element-plus/icons-vue'
import { api, session } from '../api'
import { caseStore, groupByDate, loadCases, loadSites } from '../caseStore'
import { closeDrawer, shell, toggleSidebar } from '../shell'
import ThemeSwitch from './ThemeSwitch.vue'

const route = useRoute()
const router = useRouter()
const keyword = ref('')
const pwd = reactive({ visible: false, old: '', new1: '', new2: '' })
let timer = null

const filtering = computed(() => !!(caseStore.filter.status || caseStore.filter.siteId || caseStore.filter.mine))
// 搜索只在已加载的记录里按标题和站点名过滤（列表最多 200 条），不用再请求后端。
const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return caseStore.cases
  return caseStore.cases.filter((c) => c.title.toLowerCase().includes(k) || c.site.name.toLowerCase().includes(k) || String(c.id) === k)
})
const groups = computed(() => groupByDate(filtered.value))

async function reload() {
  try {
    await loadCases()
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function onCommand(cmd) {
  if (cmd === 'logout') {
    await api.post('/api/auth/logout')
    session.user = null
    router.push('/login')
  } else if (cmd === 'password') {
    Object.assign(pwd, { visible: true, old: '', new1: '', new2: '' })
  }
}

async function changePassword() {
  if (pwd.new1 !== pwd.new2) return ElMessage.warning('两次输入的新密码不一致')
  try {
    await api.post('/api/auth/password', { oldPassword: pwd.old, newPassword: pwd.new1 })
    pwd.visible = false
    ElMessage.success('密码已修改')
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
.sidebar {
  width: var(--sidebar-width);
  height: 100%;
  display: flex;
  flex-direction: column;
  background: var(--sidebar-bg);
  border-right: 1px solid var(--border);
  padding: 10px 8px 8px;
  min-height: 0;
}
.brand-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 2px 4px 10px 8px;
}
.brand {
  font-weight: 600;
  font-size: 15px;
  color: var(--text);
  text-decoration: none;
}
.top-items,
.bottom-items {
  display: flex;
  flex-direction: column;
  gap: 1px;
}
.row {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  min-height: 36px;
  padding: 0 10px;
  border: none;
  border-radius: 8px;
  background: transparent;
  color: var(--text);
  font: inherit;
  font-size: 14px;
  text-decoration: none;
  cursor: pointer;
  text-align: left;
}
.row:hover {
  background: var(--hover);
}
.row.current {
  background: var(--active);
}
.row > .el-icon {
  color: var(--text-secondary);
  flex-shrink: 0;
}
.search {
  cursor: text;
  padding-right: 4px;
}
.search:hover {
  background: transparent;
}
.search:focus-within {
  background: var(--hover);
}
.search-input {
  flex: 1;
  min-width: 0;
  border: none;
  outline: none;
  background: transparent;
  font: inherit;
  font-size: 14px;
  color: var(--text);
  padding: 0;
}
.search-input::placeholder {
  color: var(--text-secondary);
}
.icon-button.on {
  color: var(--text);
  background: var(--active);
}
.filter-panel {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.filter-panel :deep(.el-radio-group) {
  display: flex;
}
.filter-panel :deep(.el-radio-button) {
  flex: 1;
}
.filter-panel :deep(.el-radio-button__inner) {
  width: 100%;
}
.case-list {
  flex: 1;
  overflow-y: auto;
  min-height: 0;
  margin: 6px -2px 0;
  padding: 0 2px 12px;
}
.group-label {
  font-size: 12px;
  color: var(--text-muted);
  padding: 14px 10px 4px;
}
.case {
  min-height: 34px;
}
.case-title {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.case.closed .case-title {
  color: var(--text-secondary);
}
.closed-mark {
  color: var(--text-muted);
  flex-shrink: 0;
}
.spinner {
  width: 12px;
  height: 12px;
  border: 1.5px solid var(--border-strong);
  border-top-color: var(--text);
  border-radius: 50%;
  animation: spin 0.8s linear infinite;
  flex-shrink: 0;
}
@keyframes spin {
  to { transform: rotate(360deg); }
}
.empty {
  text-align: center;
  padding: 32px 0;
  color: var(--text-muted);
  font-size: 13px;
}
.bottom-items {
  border-top: 1px solid var(--border);
  padding-top: 6px;
}
.bottom-items .el-dropdown {
  display: block;
}
.user {
  min-height: 40px;
}
.avatar {
  width: 24px;
  height: 24px;
  border-radius: 50%;
  background: var(--active);
  color: var(--text);
  font-size: 12px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}
.user-name {
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.theme-row {
  padding: 4px 8px;
}
</style>
