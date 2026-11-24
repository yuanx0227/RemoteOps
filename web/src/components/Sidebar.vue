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

    <button v-if="caseStore.archived" class="row archived-head" type="button" title="返回排查列表" @click="setArchivedView(false)">
      <el-icon :size="15"><ArrowLeft /></el-icon><span>已归档</span>
    </button>

    <div class="case-list scroll-thin" v-loading="caseStore.loading && caseStore.cases.length === 0">
      <template v-for="g in groups" :key="g.key">
        <div v-if="g.collapsible" class="group-label site">
          <button class="group-toggle" type="button" :aria-expanded="!g.collapsed"
            :title="`${g.label}（${g.items.length} 条）`" @click="toggleGroup(g.siteId)">
            <el-icon class="chevron" :class="{ open: !g.collapsed }" :size="11"><ArrowRight /></el-icon>
            <span class="group-name">{{ g.label }}</span>
          </button>
          <router-link :to="{ path: '/cases', query: { site: g.siteId } }" class="icon-button small group-add"
            :aria-label="`在${g.label}新建排查`" :title="`在${g.label}新建排查`" @click="closeDrawer">
            <el-icon :size="14"><Plus /></el-icon>
          </router-link>
        </div>
        <div v-else class="group-label">{{ g.label }}</div>
        <template v-if="!g.collapsed">
          <router-link v-for="c in g.items" :key="c.id" :to="`/cases/${c.id}`" class="row case"
            :class="{ current: String(c.id) === route.params.id, closed: c.status === 'closed', menu: menuFor === c.id }"
            :title="`${c.title}\n${c.site.name} · #${c.id}${c.user ? ' · ' + c.user : ''}`" @click="closeDrawer">
            <span class="case-title">{{ c.title }}</span>
            <span v-if="c.running" class="spinner" aria-label="排查中" />
            <el-icon v-else-if="c.status === 'closed'" class="closed-mark" :size="13"><Check /></el-icon>
            <span class="case-actions" @click.prevent.stop>
              <el-dropdown trigger="click" placement="bottom-end" @command="(cmd) => onCaseCommand(cmd, c)"
                @visible-change="(v) => (menuFor = v ? c.id : menuFor === c.id ? null : menuFor)">
                <button class="icon-button small" type="button" aria-label="更多操作" title="更多操作">
                  <el-icon :size="14"><MoreFilled /></el-icon>
                </button>
                <template #dropdown>
                  <el-dropdown-menu>
                    <el-dropdown-item :command="c.archivedAt ? 'unarchive' : 'archive'" :icon="c.archivedAt ? FolderOpened : Box">
                      {{ c.archivedAt ? '取消归档' : '归档' }}
                    </el-dropdown-item>
                    <el-dropdown-item command="delete" :icon="Delete" :disabled="c.running" class="danger-item">
                      {{ c.running ? '删除（先停止排查）' : '删除' }}
                    </el-dropdown-item>
                  </el-dropdown-menu>
                </template>
              </el-dropdown>
            </span>
          </router-link>
        </template>
      </template>
      <div v-if="!caseStore.loading && filtered.length === 0" class="empty">
        {{ keyword || filtering ? '没有符合条件的记录' : caseStore.archived ? '没有已归档的记录' : '还没有排查记录' }}
      </div>
      <button v-if="!caseStore.archived" class="row archived-entry" type="button" @click="setArchivedView(true)">
        <el-icon :size="15"><Box /></el-icon><span>已归档</span>
      </button>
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
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowLeft, ArrowRight, Box, Check, Collection, DataAnalysis, Delete, EditPen, FolderOpened, MoreFilled, Operation, Plus, Search, Setting,
} from '@element-plus/icons-vue'
import { api, session } from '../api'
import { archiveCase, caseStore, deleteCase, groupByDate, groupBySite, loadCases, loadSites, onSitesChanged } from '../caseStore'
import { closeDrawer, shell, toggleSidebar } from '../shell'
import ThemeSwitch from './ThemeSwitch.vue'

const route = useRoute()
const router = useRouter()
const keyword = ref('')
const pwd = reactive({ visible: false, old: '', new1: '', new2: '' })
let timer = null
let stopSites = null

const filtering = computed(() => !!(caseStore.filter.status || caseStore.filter.siteId || caseStore.filter.mine))
// 搜索只在已加载的记录里按标题和站点名过滤（列表最多 200 条），不用再请求后端。
const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return caseStore.cases
  return caseStore.cases.filter((c) => c.title.toLowerCase().includes(k) || c.site.name.toLowerCase().includes(k) || String(c.id) === k)
})
// 折叠了哪些站点（站点的数据库 ID），记在本地。
const COLLAPSED_KEY = 'remoteops-collapsed-sites'
const collapsedSites = ref(readCollapsedSites())
const menuFor = ref(null)

function readCollapsedSites() {
  try {
    return JSON.parse(localStorage.getItem(COLLAPSED_KEY) || '[]')
  } catch {
    return []
  }
}

function toggleGroup(siteId) {
  const set = new Set(collapsedSites.value)
  set.has(siteId) ? set.delete(siteId) : set.add(siteId)
  collapsedSites.value = [...set]
  try {
    localStorage.setItem(COLLAPSED_KEY, JSON.stringify(collapsedSites.value))
  } catch {
    // 本地存储不可用时只在本次打开期间记住。
  }
}

// 多个站点时按站点分组、可折叠；只有一个站点时不显示站点标题，按日期分组。搜索时展开所有组，免得结果藏在折叠的组里。
const groups = computed(() => {
  const bySite = groupBySite(filtered.value)
  if (!bySite) return groupByDate(filtered.value).map((g) => ({ ...g, key: `d-${g.label}`, collapsible: false, collapsed: false }))
  const searching = !!keyword.value.trim()
  return bySite.map((g) => ({
    ...g,
    key: `s-${g.siteId}`,
    collapsible: true,
    collapsed: !searching && collapsedSites.value.includes(g.siteId),
  }))
})

function setArchivedView(on) {
  caseStore.archived = on
  caseStore.cases = []
  reload()
}

async function onCaseCommand(cmd, c) {
  try {
    if (cmd === 'archive' || cmd === 'unarchive') {
      await archiveCase(c.id, cmd === 'archive')
      ElMessage.success(cmd === 'archive' ? '已归档，可以在列表底部的「已归档」里找到' : '已取消归档')
    } else if (cmd === 'delete') {
      try {
        await ElMessageBox.confirm(
          '对话、排查过程和变更记录会一起删除，无法恢复，评估统计里也不再计入。从这个 case 记下的记忆会保留。',
          `删除「${c.title}」？`,
          { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消', confirmButtonClass: 'el-button--danger' },
        )
      } catch {
        return // 取消
      }
      await deleteCase(c.id)
      ElMessage.success('已删除')
      if (String(c.id) === route.params.id) router.push('/cases')
    }
    caseStore.cases = caseStore.cases.filter((x) => x.id !== c.id)
  } catch (e) {
    ElMessage.error(e.message)
  }
  loadCases({ silent: true }).catch(() => {})
}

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
  // 站点的在线状态（新建排查、对话页上的圆点）跟着执行器上线、离线实时刷新；连上时会先推一次，相当于首次加载。
  stopSites = onSitesChanged(() => loadSites().catch(() => {}))
  await reload()
  // 列表里的「排查中」状态靠定时刷新；当前打开的 case 有自己的实时推送。
  timer = setInterval(() => loadCases({ silent: true }).catch(() => {}), 15000)
})

onBeforeUnmount(() => {
  clearInterval(timer)
  stopSites?.()
})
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
  font-size: 13px;
  color: var(--text-muted);
  padding: 14px 10px 4px;
}
.group-label.site {
  display: flex;
  align-items: center;
  gap: 4px;
  padding: 10px 4px 2px 0;
}
.group-toggle {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 4px;
  border: none;
  border-radius: 6px;
  background: transparent;
  font: inherit;
  font-size: 13px;
  color: var(--text-muted);
  cursor: pointer;
  text-align: left;
  padding: 4px 6px;
}
.group-toggle:hover {
  color: var(--text-secondary);
}
.group-add {
  width: 24px;
  height: 24px;
  color: var(--text-muted);
  text-decoration: none;
}
.group-add:hover {
  color: var(--text);
}
.chevron {
  transition: transform 0.15s;
  flex-shrink: 0;
}
.chevron.open {
  transform: rotate(90deg);
}
.group-name {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.case {
  min-height: 34px;
  padding-right: 4px;
}
/* 「更多操作」按钮平时隐藏，悬停、当前打开或菜单展开时显示；手机上没有悬停，一直显示。 */
.case-actions {
  display: none;
  flex-shrink: 0;
}
.case:hover .case-actions,
.case.current .case-actions,
.case.menu .case-actions {
  display: inline-flex;
}
@media (hover: none) {
  .case-actions {
    display: inline-flex;
  }
}
.case-actions .icon-button {
  width: 24px;
  height: 24px;
}
:global(.el-dropdown-menu__item.danger-item:not(.is-disabled)) {
  color: var(--el-color-danger);
}
.archived-head {
  margin-top: 6px;
  color: var(--text-secondary);
}
.archived-entry {
  margin-top: 12px;
  color: var(--text-secondary);
  min-height: 32px;
  font-size: 13px;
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
  font-size: 13px;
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
