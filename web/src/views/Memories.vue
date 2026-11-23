<template>
  <div class="memories">
    <header class="page-head">
      <SidebarToggle />
      <h1 class="page-title">记忆</h1>
      <span class="count muted">{{ list.length }} 条</span>
      <span class="spacer" />
      <el-button @click="startAdd">添加</el-button>
    </header>
    <p class="intro muted">运维在排查中教给 agent 的业务知识。记下即生效，以后的每次排查都会带上；不对的直接改或删。</p>

    <el-input v-model="keyword" placeholder="搜索" clearable class="search" />

    <div v-if="adding" class="item editing">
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
          <div class="content">{{ m.content }}</div>
          <div class="meta">
            <span class="scope-tag" :class="{ site: m.site }">{{ m.site ? m.site.name : '全局' }}</span>
            <span>{{ sourceText(m) }}</span>
            <router-link v-if="m.caseId" :to="`/cases/${m.caseId}`" class="case-link">#{{ m.caseId }}</router-link>
            <span v-if="m.createdBy">· {{ m.createdBy }}</span>
            <span>· {{ formatDate(m.updatedAt) }}</span>
            <span class="spacer" />
            <button class="icon-button small" type="button" title="修改" aria-label="修改" @click="startEdit(m)"><el-icon><EditPen /></el-icon></button>
            <button class="icon-button small" type="button" title="删除" aria-label="删除" @click="remove(m)"><el-icon><Delete /></el-icon></button>
          </div>
        </template>
      </div>
      <div v-if="!loading && filtered.length === 0" class="empty muted">
        {{ keyword ? '没有符合条件的记忆' : '还没有记忆。排查时纠正 agent 或告诉它业务规则，它会自己记下来。' }}
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Delete, EditPen } from '@element-plus/icons-vue'
import { api } from '../api'
import SidebarToggle from '../components/SidebarToggle.vue'

const list = ref([])
const sites = ref([])
const loading = ref(false)
const saving = ref(false)
const keyword = ref('')
const adding = ref(false)
const editingId = ref(null)
const draft = reactive({ content: '', siteId: 0 })

const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return list.value
  return list.value.filter((m) => m.content.toLowerCase().includes(k) || (m.site?.name || '全局').toLowerCase().includes(k))
})

const sources = { agent: '排查中记下', rootcause: '结案根因提炼', manual: '手动添加' }
const sourceText = (m) => sources[m.source] || m.source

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
  Object.assign(draft, { content: '', siteId: 0 })
  adding.value = true
}

function startEdit(m) {
  adding.value = false
  Object.assign(draft, { content: m.content, siteId: m.site?.id || 0 })
  editingId.value = m.id
}

async function save(request) {
  if (!draft.content.trim()) return ElMessage.warning('内容不能为空')
  saving.value = true
  try {
    await request({ content: draft.content, siteId: draft.siteId || null })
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

onMounted(async () => {
  sites.value = await api.get('/api/sites').catch(() => [])
  load()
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
  font-size: 12px;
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
