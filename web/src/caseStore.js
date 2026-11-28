import { reactive } from 'vue'
import { api } from './api'

/** 左侧 case 列表和站点列表，排查相关页面共用。 */
export const caseStore = reactive({
  cases: [],
  sites: [],
  loading: false,
  filter: { status: '', siteId: null, mine: false },
  /** 侧栏正在看已归档的 case（默认列表不含已归档的）。 */
  archived: false,
})

export async function loadCases({ silent = false } = {}) {
  if (!silent) caseStore.loading = true
  const archived = caseStore.archived
  try {
    const q = new URLSearchParams()
    const { status, siteId, mine } = caseStore.filter
    if (status) q.set('status', status)
    if (siteId) q.set('siteId', siteId)
    if (mine) q.set('mine', 'true')
    if (archived) q.set('archived', 'true')
    const list = await api.get(`/api/cases?${q}`)
    // 请求期间切换了「已归档」视图（定时刷新可能和切换撞上），丢掉过时的结果。
    if (archived === caseStore.archived) caseStore.cases = list
  } finally {
    caseStore.loading = false
  }
}

export const archiveCase = (id, archived) => api.post(`/api/cases/${id}/${archived ? 'archive' : 'unarchive'}`)

export const deleteCase = (id) => api.del(`/api/cases/${id}`)

/**
 * 按站点分组，组的顺序按组里最近更新的 case（列表本身已按更新时间倒序）。
 * 只有一个站点时返回 null，侧栏退回按日期分组、不显示站点标题。
 */
export function groupBySite(cases) {
  const map = new Map()
  for (const c of cases) {
    if (!map.has(c.site.id)) map.set(c.site.id, { siteId: c.site.id, label: c.site.name, items: [] })
    map.get(c.site.id).items.push(c)
  }
  return map.size > 1 ? [...map.values()] : null
}

export async function loadSites() {
  caseStore.sites = await api.get('/api/sites')
  return caseStore.sites
}

// 执行器上线、离线、等待接入时云端推送 changed（/api/sites/stream），各页面收到后重新拉取自己的列表。
// 所有订阅共用一个连接；断线时浏览器会自动重连，连上时云端会先推一次，错过的变化也能补上。
const siteListeners = new Set()
let siteSource = null

/** 订阅执行器状态变化，返回取消订阅的函数。 */
export function onSitesChanged(fn) {
  siteListeners.add(fn)
  if (!siteSource) {
    siteSource = new EventSource('/api/sites/stream')
    siteSource.addEventListener('changed', () => siteListeners.forEach((f) => f()))
  } else if (siteSource.readyState === EventSource.OPEN) {
    // 连接已经由别的页面（侧栏）建好，连上时那一次推送早就过去了，后来订阅的要自己先拉一次。
    queueMicrotask(fn)
  }
  return () => {
    siteListeners.delete(fn)
    if (siteListeners.size === 0 && siteSource) {
      siteSource.close()
      siteSource = null
    }
  }
}

/** 按「今天 / 昨天 / 最近 7 天 / 更早」分组，和常见 AI 工具的会话列表一致。 */
export function groupByDate(cases) {
  const startOfToday = new Date()
  startOfToday.setHours(0, 0, 0, 0)
  const day = 24 * 3600 * 1000
  const groups = [
    { label: '今天', from: startOfToday.getTime(), items: [] },
    { label: '昨天', from: startOfToday.getTime() - day, items: [] },
    { label: '最近 7 天', from: startOfToday.getTime() - 6 * day, items: [] },
    { label: '更早', from: -Infinity, items: [] },
  ]
  for (const c of cases) {
    const t = new Date(c.updatedAt).getTime()
    groups.find((g) => t >= g.from).items.push(c)
  }
  return groups.filter((g) => g.items.length > 0)
}

/**
 * 变更工具：agent 调用时只是登记一个待确认的请求，立刻返回（docs/adr/0015）。
 * 排查步骤里这一步的耗时只是登记用的时间，不显示；真正的执行用时显示在变更卡片上。
 */
export const changeTools = new Set(['service_control', 'run_command'])

/** 工具的中文名，显示在排查步骤里。没有收录的直接显示工具名。 */
export const toolLabels = {
  system_overview: '系统概况',
  list_services: '服务列表',
  service_status: '服务状态',
  service_control: '提出服务操作',
  run_command: '提出执行命令',
  top_processes: '进程占用',
  system_events: '系统事件日志',
  list_files: '列出文件',
  read_file: '读取文件',
  search_logs: '搜索日志',
  list_devices: '查设备台账',
  ping: 'Ping',
  check_port: '检测端口',
  modbus_read: '读 Modbus 寄存器',
  db_list: '业务库列表',
  db_schema: '查表结构',
  db_query: '查询业务库',
  db_template: '执行查询模板',
  code_list: '浏览源码目录',
  code_search: '搜索源码',
  code_read: '读取源码',
  memory_read: '查看记忆',
  memory_save: '记住',
  memory_update: '修改记忆',
  memory_delete: '删除记忆',
}
