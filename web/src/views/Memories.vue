<template>
  <div class="memories">
    <header class="page-head">
      <SidebarToggle />
      <h1 class="page-title">记忆</h1>
      <span class="count muted">{{ list.length }} 条</span>
      <span class="spacer" />
      <el-button @click="openHistory(null)">变更记录</el-button>
      <el-button @click="startAdd">添加</el-button>
    </header>
    <p class="intro muted">agent 在排查中积累的业务知识，由它自己记、自己改、定期自己整理，不需要人工维护。常用的会直接带进提示词，其余只带标题、用到时再读；结案评价会给用到的记忆加减分。每次变更都有记录，记错了可以在变更记录里恢复。</p>

    <div v-if="curationRows.length" class="curations">
      <div v-for="row in curationRows" :key="row.site.id" class="curation muted">
        <span>{{ curationRows.length > 1 ? `${row.site.name}：` : '' }}自动整理</span>
        <template v-if="row.last">
          <span>{{ formatTime(row.last.time) }}</span>
          <span>· {{ row.last.summary }}</span>
        </template>
        <span v-else>还没有进行过</span>
        <el-button size="small" text :loading="curating === row.site.id" @click="curate(row.site)">立即整理</el-button>
      </div>
    </div>

    <el-input v-model="keyword" placeholder="搜索" clearable class="search" />

    <div v-if="adding" class="item editing">
      <el-input v-model="draft.title" maxlength="60" show-word-limit placeholder="什么情况下用得上，例如：按化验单号查化验数据时（正文不超过 80 字可不填）" class="title-input" />
      <el-input v-model="draft.content" type="textarea" :autosize="{ minRows: 2, maxRows: 8 }" maxlength="500" show-word-limit
        placeholder="一条完整的规则，例如：化验单号 = 5 + yyyyMMdd + 序号，存在 T_WPC_StandardCode.FifthCode" />
      <div class="edit-bar">
        <el-select v-model="draft.siteId" size="small" class="scope">
          <el-option :value="0" label="全局（所有站点）" />
          <el-option v-for="s in sites" :key="s.id" :value="s.id" :label="`仅 ${s.name}`" />
        </el-select>
        <span class="spacer" />
        <el-button size="small" @click="adding = false">取消</el-button>
        <el-button size="small" type="primary" :loading="saving" @click="saveNew">保存</el-button>
      </div>
    </div>

    <div v-loading="loading" class="list">
      <div v-for="m in filtered" :key="m.id" class="item" :class="{ editing: editingId === m.id }">
        <template v-if="editingId === m.id">
          <el-input v-model="draft.title" maxlength="60" show-word-limit placeholder="什么情况下用得上，例如：按化验单号查化验数据时（正文不超过 80 字可不填）" class="title-input" />
          <el-input v-model="draft.content" type="textarea" :autosize="{ minRows: 2, maxRows: 8 }" maxlength="500" show-word-limit />
          <div class="edit-bar">
            <el-select v-model="draft.siteId" size="small" class="scope">
              <el-option :value="0" label="全局（所有站点）" />
              <el-option v-for="s in sites" :key="s.id" :value="s.id" :label="`仅 ${s.name}`" />
            </el-select>
            <span class="spacer" />
            <el-button size="small" @click="editingId = null">取消</el-button>
            <el-button size="small" type="primary" :loading="saving" @click="saveEdit(m)">保存</el-button>
          </div>
        </template>
        <template v-else>
          <div v-if="m.title" class="title">{{ m.title }}</div>
          <div class="content">{{ m.content }}</div>
          <div class="meta">
            <span class="scope-tag" :class="{ site: m.site }">{{ m.site ? m.site.name : '全局' }}</span>
            <span>{{ sourceText(m) }}</span>
            <router-link v-if="m.caseId" :to="`/cases/${m.caseId}`" class="case-link">#{{ m.caseId }}</router-link>
            <span v-if="m.createdBy">· {{ m.createdBy }}</span>
            <span>· {{ formatDate(m.updatedAt) }}</span>
            <span v-if="m.hitCount">· 读过 {{ m.hitCount }} 次</span>
            <span v-if="m.helpful">· 帮上忙 {{ m.helpful }} 次</span>
            <span v-if="m.harmful" :class="{ doubtful: m.harmful > m.helpful }">· 答错 {{ m.harmful }} 次</span>
            <span class="spacer" />
            <button class="icon-button small" type="button" title="变更记录" aria-label="变更记录" @click="openHistory(m)"><el-icon><Clock /></el-icon></button>
            <button class="icon-button small" type="button" title="修改" aria-label="修改" @click="startEdit(m)"><el-icon><EditPen /></el-icon></button>
            <button class="icon-button small" type="button" title="删除" aria-label="删除" @click="remove(m)"><el-icon><Delete /></el-icon></button>
          </div>
        </template>
      </div>
      <div v-if="!loading && filtered.length === 0" class="empty muted">
        {{ keyword ? '没有符合条件的记忆' : '还没有记忆。排查时纠正 agent 或告诉它业务规则，它会自己记下来。' }}
      </div>
    </div>

    <el-drawer v-model="historyOpen" :title="historyFor ? `记忆 #${historyFor.id} 的变更记录` : '记忆变更记录'" 
      :size="shell.mobile ? '100%' : '520px'">
      <div v-loading="historyLoading" class="revisions">
        <div v-for="r in revisions" :key="r.id" class="revision">
          <div class="rev-head">
            <span class="action-tag" :class="r.action">{{ actionText[r.action] || r.action }}</span>
            <span v-if="!historyFor">#{{ r.memoryId }}</span>
            <span class="muted">{{ sourceText(r) }}<template v-if="r.user"> · {{ r.user }}</template></span>
            <router-link v-if="r.caseId" :to="`/cases/${r.caseId}`" class="case-link">#{{ r.caseId }}</router-link>
            <span class="spacer" />
            <span class="muted">{{ formatTime(r.time) }}</span>
          </div>
          <div v-if="r.reason" class="reason muted">理由：{{ r.reason }}</div>
          <div v-if="r.title" class="title">{{ r.title }}</div>
          <div class="content" :class="{ deleted: r.action === 'delete' }">{{ r.content }}</div>
          <div class="rev-foot">
            <span class="scope-tag" :class="{ site: r.site }">{{ r.site ? r.site.name : '全局' }}</span>
            <span class="spacer" />
            <el-button size="small" text :loading="restoring === r.id" @click="restore(r)">
              {{ r.exists ? '恢复到这个版本' : '恢复这条记忆' }}
            </el-button>
          </div>
        </div>
        <div v-if="!historyLoading && revisions.length === 0" class="empty muted">没有变更记录</div>
      </div>
    </el-drawer>
  </div>
</template>

<script setup>
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Clock, Delete, EditPen } from '@element-plus/icons-vue'
import { api } from '../api'
import SidebarToggle from '../components/SidebarToggle.vue'
import { shell } from '../shell'

const list = ref([])
const sites = ref([])
const loading = ref(false)
const saving = ref(false)
const keyword = ref('')
const adding = ref(false)
const editingId = ref(null)
const draft = reactive({ title: '', content: '', siteId: 0 })
const historyOpen = ref(false)
const historyFor = ref(null)
const historyLoading = ref(false)
const revisions = ref([])
const restoring = ref(null)
const curations = ref([])
const curating = ref(null)

/** 每个站点最近一次自动整理（站点能看到的记忆 = 全局 + 该站点）。 */
const curationRows = computed(() =>
  sites.value.map((s) => ({ site: s, last: curations.value.find((c) => c.site.id === s.id) })))

const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return list.value
  return list.value.filter((m) => m.content.toLowerCase().includes(k) || (m.title || '').toLowerCase().includes(k) || (m.site?.name || '全局').toLowerCase().includes(k))
})

const sources = { agent: '排查中记下', rootcause: '结案根因提炼', manual: '手动添加', curator: '自动整理' }
const sourceText = (m) => sources[m.source] || m.source
const actionText = { create: '新增', update: '修改', delete: '删除', restore: '恢复' }

function formatTime(t) {
  const d = new Date(t)
  const pad = (n) => String(n).padStart(2, '0')
  return `${formatDate(t)} ${pad(d.getHours())}:${pad(d.getMinutes())}`
}

function formatDate(t) {
  const d = new Date(t)
  return `${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()}`
}

async function load() {
  loading.value = true
  try {
    list.value = await api.get('/api/memories')
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}

function startAdd() {
  editingId.value = null
  Object.assign(draft, { title: '', content: '', siteId: 0 })
  adding.value = true
}

function startEdit(m) {
  adding.value = false
  Object.assign(draft, { title: m.title || '', content: m.content, siteId: m.site?.id || 0 })
  editingId.value = m.id
}

async function save(request) {
  if (!draft.content.trim()) return ElMessage.warning('内容不能为空')
  saving.value = true
  try {
    await request({ title: draft.title, content: draft.content, siteId: draft.siteId || null })
    adding.value = false
    editingId.value = null
    await load()
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    saving.value = false
  }
}

const saveNew = () => save((body) => api.post('/api/memories', body))
const saveEdit = (m) => save((body) => api.put(`/api/memories/${m.id}`, body))

async function remove(m) {
  try {
    await ElMessageBox.confirm(m.content, '删除这条记忆？', { confirmButtonText: '删除', cancelButtonText: '取消', type: 'warning' })
  } catch {
    return
  }
  try {
    await api.del(`/api/memories/${m.id}`)
    list.value = list.value.filter((x) => x.id !== m.id)
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function openHistory(m) {
  historyFor.value = m
  historyOpen.value = true
  historyLoading.value = true
  revisions.value = []
  try {
    revisions.value = await api.get(m ? `/api/memories/revisions?memoryId=${m.id}` : '/api/memories/revisions')
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    historyLoading.value = false
  }
}

async function restore(r) {
  restoring.value = r.id
  try {
    await api.post(`/api/memories/revisions/${r.id}/restore`, {})
    ElMessage.success(r.exists ? '已恢复到这个版本' : '已恢复这条记忆')
    await Promise.all([load(), openHistory(historyFor.value)])
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    restoring.value = null
  }
}

async function loadCurations() {
  curations.value = await api.get('/api/memories/curations').catch(() => [])
}

async function curate(site) {
  curating.value = site.id
  try {
    const r = await api.post(`/api/memories/curate?siteId=${site.id}`, {})
    ElMessage.success(`整理完成：${r.summary}`)
    await Promise.all([load(), loadCurations()])
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    curating.value = null
  }
}

onMounted(async () => {
  sites.value = await api.get('/api/sites').catch(() => [])
  load()
  loadCurations()
})
</script>

<style scoped>
.memories {
  width: 100%;
  max-width: 860px;
  margin: 0 auto;
  padding: 12px 16px 32px;
}
.page-head {
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 36px;
}
.spacer {
  flex: 1;
}
.count {
  font-size: 13px;
}
.intro {
  margin: 4px 0 14px;
  line-height: 1.6;
}
.search {
  margin-bottom: 12px;
}
.curations {
  margin: -6px 0 12px;
}
.curation {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 6px;
  font-size: 13px;
}
.doubtful {
  color: var(--el-color-danger);
}
.list {
  min-height: 120px;
}
.item {
  padding: 12px 4px;
  border-bottom: 1px solid var(--border);
}
.item.editing {
  padding: 12px;
  border: 1px solid var(--border-strong);
  border-radius: 12px;
  margin-bottom: 8px;
}
.title {
  font-weight: 600;
  font-size: 14px;
  line-height: 1.6;
}
.title-input {
  margin-bottom: 8px;
}
.content.deleted {
  text-decoration: line-through;
  color: var(--text-muted);
}
.revision {
  padding: 10px 0;
  border-bottom: 1px solid var(--border);
}
.rev-head,
.rev-foot {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 8px;
  font-size: 13px;
}
.rev-head {
  margin-bottom: 4px;
}
.rev-foot {
  margin-top: 4px;
}
.reason {
  font-size: 13px;
  margin-bottom: 4px;
}
.action-tag {
  padding: 0 7px;
  border-radius: 999px;
  border: 1px solid var(--border-strong);
  line-height: 18px;
}
.content {
  white-space: pre-wrap;
  word-break: break-word;
  line-height: 1.7;
  font-size: 14px;
}
.meta {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 6px;
  margin-top: 4px;
  font-size: 13px;
  color: var(--text-muted);
}
.scope-tag {
  padding: 0 7px;
  border-radius: 999px;
  border: 1px solid var(--border);
  color: var(--text-secondary);
  line-height: 18px;
}
.case-link {
  color: var(--text-secondary);
}
.edit-bar {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
}
.scope {
  width: 180px;
}
.empty {
  text-align: center;
  padding: 40px 0;
  line-height: 1.7;
}
</style>
