<template>
  <div class="page">
    <div class="toolbar">
      <h1 class="page-title">站点管理</h1>
      <span class="spacer" />
      <el-button @click="load">刷新</el-button>
      <el-button type="primary" @click="openEdit(null)">新建站点</el-button>
    </div>

    <div v-if="pending.length" class="pending">
      <div class="pending-head">
        <b>待接入的执行器（{{ pending.length }}）</b>
        <span class="muted">现场运行执行器后会出现在这里。点「接入」，输入执行器窗口里显示的配对码，就能新建站点或绑定到已有站点。</span>
      </div>
      <el-table :data="pending" size="small">
        <el-table-column label="主机" min-width="150">
          <template #default="{ row }">
            <div>{{ row.hostname }}</div>
            <div class="muted">{{ row.remoteIp }} · 已等待 {{ since(row.connectedAt) }}</div>
          </template>
        </el-table-column>
        <el-table-column label="系统" prop="os" min-width="180" show-overflow-tooltip />
        <el-table-column label="执行器版本" prop="version" width="100" />
        <el-table-column label="现场版本" width="100">
          <template #default="{ row }">{{ row.productVersion || '未上报' }}</template>
        </el-table-column>
        <el-table-column label="操作" width="110" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" @click="openEnroll(row)">接入</el-button>
            <el-button link type="danger" @click="reject(row)">拒绝</el-button>
          </template>
        </el-table-column>
      </el-table>
    </div>
    <div v-else class="muted hint">新站点不用改执行器配置：在现场直接运行执行器，它会出现在这里的「待接入的执行器」里，输入配对码即可接入。</div>

    <el-table :data="sites" v-loading="loading" empty-text="还没有站点">
      <el-table-column label="站点" min-width="160">
        <template #default="{ row }">
          <div>{{ row.state.name }}</div>
          <div class="muted">{{ row.state.siteId }}{{ row.state.aliases.length ? ' · ' + row.state.aliases.join('、') : '' }}</div>
        </template>
      </el-table-column>
      <el-table-column label="执行器" width="110">
        <template #default="{ row }">
          <el-tag :type="row.state.online ? 'success' : 'info'" size="small">{{ row.state.online ? '在线' : '离线' }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="执行器版本 / 系统" min-width="180">
        <template #default="{ row }">
          <span v-if="row.state.online">{{ row.state.executorVersion }} · {{ row.state.os }}</span>
        </template>
      </el-table-column>
      <el-table-column label="变更" width="110">
        <template #default="{ row }">
          <el-tooltip v-if="row.state.online" placement="top"
            :content="row.state.allowChanges ? (row.state.allowShell ? 'agent 可以提出启停服务和执行命令' : 'agent 可以提出启停服务（allowShell 是 false，不能执行命令）') + '，运维确认后执行' : '执行器的 executor.json 里 allowChanges 是 false，只能只读排查'">
            <el-tag :type="row.state.allowChanges ? 'success' : 'info'" size="small" effect="plain">{{ row.state.allowChanges ? '允许' : '已关闭' }}</el-tag>
          </el-tooltip>
        </template>
      </el-table-column>
      <el-table-column label="现场版本" width="110">
        <template #default="{ row }">{{ row.state.productVersion || (row.state.online ? '未上报' : '') }}</template>
      </el-table-column>
      <el-table-column label="代码仓库" min-width="160" show-overflow-tooltip>
        <template #default="{ row }">
          <span v-if="row.repoUrl">{{ row.repoType }} · {{ row.repoBranch || '默认分支' }}</span>
          <span v-else class="muted">未配置</span>
        </template>
      </el-table-column>
      <el-table-column label="操作" :width="shell.mobile ? 140 : 270" fixed="right" class-name="ops">
        <template #default="{ row }">
          <el-button link type="primary" @click="openEdit(row)">编辑</el-button>
          <el-button link type="primary" @click="showTools(row)">工具</el-button>
          <el-button link type="danger" @click="resetToken(row)">重置令牌</el-button>
          <el-button link type="danger" @click="removeSite(row)">删除</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-dialog v-model="edit.visible" :title="edit.id ? '编辑站点' : '新建站点'" width="640px" top="6vh">
      <el-form label-width="110px" @submit.prevent>
        <el-divider content-position="left">基本信息</el-divider>
        <el-form-item label="站点标识" required>
          <el-input v-model="form.siteId" placeholder="字母、数字、短横线，例如 site-a；站点知识库目录用这个名字" />
        </el-form-item>
        <el-form-item label="名称" required><el-input v-model="form.name" placeholder="例如 A厂" /></el-form-item>
        <el-form-item label="别名"><el-input v-model="form.aliasesText" placeholder="多个用逗号分隔" /></el-form-item>
        <el-form-item label="站点概况">
          <el-input v-model="form.description" type="textarea" :rows="3" placeholder="业务类型、服务器、主要系统、网络结构、注意事项，会放进提示词" />
        </el-form-item>

        <el-divider content-position="left">产品代码仓库（读源码和研发文档）</el-divider>
        <el-form-item label="类型">
          <el-radio-group v-model="form.repoType">
            <el-radio value="git">Gitea（git）</el-radio>
            <el-radio value="svn">SVN</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="仓库地址"><el-input v-model="form.repoUrl" placeholder="留空表示不读代码。git 填克隆地址；svn 填仓库根地址" /></el-form-item>
        <el-form-item label="分支">
          <el-input v-model="form.repoBranch" :placeholder="form.repoType === 'svn' ? '默认 trunk，定制版例如 branches/A厂' : '默认分支留空，定制版填对应分支名'" />
        </el-form-item>
        <el-form-item label="标签规则">
          <el-input v-model="form.tagPattern" :placeholder="form.repoType === 'svn' ? '默认 tags/{version}' : '默认 v{version}'" />
          <div class="muted">执行器上报的现场版本号替换 {version} 后得到标签；找不到标签时读分支的最新代码。</div>
        </el-form-item>
        <el-form-item label="研发文档目录"><el-input v-model="form.docsPath" placeholder="默认 docs/ops" /></el-form-item>

        <el-divider content-position="left">大模型（留空则使用全局配置）</el-divider>
        <el-form-item label="接口地址"><el-input v-model="form.llmBaseUrl" placeholder="例如私有化部署 http://10.0.0.5:8000/v1" /></el-form-item>
        <el-form-item label="模型"><el-input v-model="form.llmModel" /></el-form-item>
        <el-form-item label="Key 环境变量"><el-input v-model="form.llmApiKeyEnv" placeholder="不需要 Key 时留空" /></el-form-item>
        <el-form-item label="思考模式"><el-input v-model="form.llmThinking" placeholder="enabled / disabled；填 - 表示不发送" /></el-form-item>
        <el-form-item label="思考强度"><el-input v-model="form.llmReasoningEffort" placeholder="low / high / max；填 - 表示不发送" /></el-form-item>
        <el-form-item label="能看图">
          <el-switch v-model="form.llmImages" :disabled="!form.llmBaseUrl" />
          <div class="muted">填了接口地址时生效：模型支持图片输入才打开，打开后运维可以在排查里附截图。不填接口地址时按全局配置。附 PDF、Word、Excel 等文件要用 DeepSeek 官方接口的文件解析，只有接口地址是 api.deepseek.com 时才能用。</div>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="edit.visible = false">取消</el-button>
        <el-button type="primary" :loading="edit.saving" @click="save">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="enroll.visible" title="接入执行器" width="560px">
      <el-form label-width="96px" @submit.prevent>
        <el-form-item label="主机">{{ enroll.row?.hostname }}<span class="muted">（{{ enroll.row?.remoteIp }}）</span></el-form-item>
        <el-form-item label="配对码" required>
          <el-input v-model="enroll.code" maxlength="7" placeholder="现场执行器窗口里显示的 6 位数字" style="width: 220px" />
          <div class="muted">配对码只显示在现场执行器的窗口里，用来确认接入的是你要的那台机器。</div>
        </el-form-item>
        <el-form-item label="接入到">
          <el-radio-group v-model="enroll.mode">
            <el-radio value="new">新建站点</el-radio>
            <el-radio value="existing" :disabled="!sites.length">已有站点</el-radio>
          </el-radio-group>
        </el-form-item>
        <template v-if="enroll.mode === 'new'">
          <el-form-item label="名称" required><el-input v-model="enroll.name" placeholder="例如 B厂" /></el-form-item>
          <el-form-item label="站点标识" required>
            <el-input v-model="enroll.siteId" placeholder="字母、数字、短横线，例如 site-b" />
          </el-form-item>
        </template>
        <template v-else>
          <el-form-item label="站点" required>
            <el-select v-model="enroll.existingId" filterable placeholder="选择站点" style="width: 100%">
              <el-option v-for="s in sites" :key="s.state.id" :value="s.state.id"
                :label="`${s.state.name}（${s.state.siteId}）${s.state.online ? ' · 执行器在线' : ''}`" />
            </el-select>
          </el-form-item>
          <el-alert v-if="enrollTarget?.state.online" type="warning" :closable="false" show-icon
            :title="`${enrollTarget.state.name} 现在有执行器在线。接入后会更换这个站点的令牌，原来的执行器立即断开并失效。`" />
          <el-alert v-else type="info" :closable="false" show-icon title="会更换这个站点的令牌：用来替换现场的机器，或给旧站点换成自动接入。" />
        </template>
      </el-form>
      <template #footer>
        <el-button @click="enroll.visible = false">取消</el-button>
        <el-button type="primary" :loading="enroll.saving" @click="approve">接入</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="token.visible" title="执行器令牌" width="600px">
      <el-alert type="info" :closable="false" show-icon title="一般不需要手工填令牌：在现场直接运行执行器，在本页「待接入的执行器」里接入到这个站点即可。" />
      <el-alert type="warning" :closable="false" show-icon style="margin-top: 8px" title="要手工配置时，令牌只显示这一次，请填进现场执行器的 executor.json。" />
      <pre class="mono" style="margin-top: 12px">{{ tokenSnippet }}</pre>
      <template #footer>
        <el-button @click="copy">复制</el-button>
        <el-button type="primary" @click="token.visible = false">我已保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="tools.visible" :title="`${tools.site} 的工具`" width="720px">
      <el-table :data="tools.list" size="small" empty-text="执行器离线，也没有配置代码仓库">
        <el-table-column prop="source" label="来源" width="70" />
        <el-table-column prop="name" label="工具" width="200" />
        <el-table-column prop="description" label="说明" />
      </el-table>
    </el-dialog>
  </div>
</template>

<script setup>
import { computed, onMounted, onUnmounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api } from '../api'
import { onSitesChanged } from '../caseStore'
import { shell } from '../shell'

const sites = ref([])
const loading = ref(false)
const edit = reactive({ visible: false, id: null, saving: false })
const form = reactive({})
const token = reactive({ visible: false, siteId: '', value: '' })
const tools = reactive({ visible: false, site: '', list: [] })
const pending = ref([])
const enroll = reactive({ visible: false, row: null, code: '', mode: 'new', name: '', siteId: '', existingId: null, saving: false })
const now = ref(Date.now())
const enrollTarget = computed(() => sites.value.find(s => s.state.id === enroll.existingId))

const tokenSnippet = computed(() =>
  `"token": "${token.value}",\n"cloudUrl": "${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/ws/executor"`)

async function loadPending() {
  try {
    pending.value = await api.get('/api/admin/executors/pending')
    now.value = Date.now()
  } catch {
    // 轮询失败不打扰，下次再试。
  }
}

function since(t) {
  const s = Math.max(0, Math.round((now.value - new Date(t).getTime()) / 1000))
  return s < 60 ? `${s} 秒` : s < 3600 ? `${Math.floor(s / 60)} 分钟` : `${Math.floor(s / 3600)} 小时`
}

/** 用主机名猜一个站点标识，管理员可以改。 */
function guessSiteId(hostname) {
  const id = (hostname || '').toLowerCase().replace(/[^a-z0-9_-]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 64)
  return id && !sites.value.some(s => s.state.siteId.toLowerCase() === id) ? id : ''
}

function openEnroll(row) {
  Object.assign(enroll, {
    visible: true, row, code: '', mode: 'new', name: '', siteId: guessSiteId(row.hostname), existingId: null, saving: false,
  })
}

async function approve() {
  const body = { pairingCode: enroll.code }
  if (enroll.mode === 'existing') {
    if (!enroll.existingId) return ElMessage.warning('请选择站点')
    body.existingSiteId = enroll.existingId
  } else {
    Object.assign(body, { name: enroll.name, siteId: enroll.siteId })
  }
  enroll.saving = true
  try {
    const res = await api.post(`/api/admin/executors/pending/${enroll.row.id}/approve`, body)
    enroll.visible = false
    ElMessage.success(`已接入 ${res.name}，执行器几秒内会上线`)
    await load() // 执行器保存令牌后重连，上线状态由推送刷新
    if (res.created) {
      // 新站点接着补充概况和代码仓库
      const row = sites.value.find(s => s.state.id === res.id)
      if (row) openEdit(row)
    }
  } catch (e) {
    ElMessage.error(e.message)
    loadPending()
  } finally {
    enroll.saving = false
  }
}

async function reject(row) {
  try {
    await ElMessageBox.confirm(`拒绝后，${row.hostname}（${row.remoteIp}）上的执行器会停止运行。确定拒绝吗？`, '拒绝接入', { type: 'warning' })
  } catch {
    return
  }
  try {
    await api.post(`/api/admin/executors/pending/${row.id}/reject`)
  } catch (e) {
    ElMessage.error(e.message)
  }
  loadPending()
}

async function load({ silent = false } = {}) {
  if (!silent) loading.value = true
  try {
    sites.value = await api.get('/api/admin/sites')
  } catch (e) {
    if (!silent) ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}

function openEdit(row) {
  const s = row || { state: { siteId: '', name: '', aliases: [] } }
  Object.assign(form, {
    siteId: s.state.siteId,
    name: s.state.name,
    aliasesText: s.state.aliases.join('，'),
    description: s.description || '',
    repoType: s.repoType || 'git',
    repoUrl: s.repoUrl || '',
    repoBranch: s.repoBranch || '',
    tagPattern: s.tagPattern || '',
    docsPath: s.docsPath || '',
    llmBaseUrl: s.llmBaseUrl || '',
    llmModel: s.llmModel || '',
    llmApiKeyEnv: s.llmApiKeyEnv || '',
    llmThinking: s.llmThinking || '',
    llmReasoningEffort: s.llmReasoningEffort || '',
    llmImages: !!s.llmImages,
  })
  Object.assign(edit, { visible: true, id: row?.state.id ?? null, saving: false })
}

async function save() {
  const body = { ...form, aliases: form.aliasesText.split(/[,，、\s]+/).filter(Boolean) }
  delete body.aliasesText
  edit.saving = true
  try {
    if (edit.id) {
      await api.put(`/api/admin/sites/${edit.id}`, body)
      ElMessage.success('已保存')
    } else {
      const res = await api.post('/api/admin/sites', body)
      Object.assign(token, { visible: true, siteId: body.siteId, value: res.token })
    }
    edit.visible = false
    load()
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    edit.saving = false
  }
}

async function resetToken(row) {
  try {
    await ElMessageBox.confirm(`重置后，${row.state.name} 现场执行器的旧令牌立即失效。通过「接入」保存令牌的执行器会自动回到「待接入的执行器」，重新接入即可；令牌是手工写在 executor.json 里的，要改成新令牌。确定重置吗？`, '重置令牌', { type: 'warning' })
  } catch {
    return
  }
  try {
    const res = await api.post(`/api/admin/sites/${row.state.id}/token`)
    Object.assign(token, { visible: true, siteId: row.state.siteId, value: res.token })
    load()
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function removeSite(row) {
  const { id, siteId, name } = row.state
  const data = row.caseCount
    ? `该站点的 ${row.caseCount} 个排查记录（含 ${row.changeCount} 条变更审计记录）、站点记忆和用户授权会一起删除，无法恢复。`
    : '站点记忆和用户授权会一起删除，无法恢复。'
  try {
    await ElMessageBox.prompt(
      `${data}现场执行器的令牌随即失效。请输入站点标识 ${siteId} 确认删除：`,
      `删除站点「${name}」`,
      {
        type: 'warning',
        confirmButtonText: '删除',
        confirmButtonClass: 'el-button--danger',
        inputPlaceholder: siteId,
        inputValidator: v => v === siteId || '站点标识不一致',
      })
  } catch {
    return
  }
  try {
    await api.del(`/api/admin/sites/${id}`)
    ElMessage.success(`已删除站点「${name}」`)
    load()
  } catch (e) {
    ElMessage.error(e.message)
  }
}

async function showTools(row) {
  tools.list = await api.get(`/api/sites/${row.state.id}/tools`)
  tools.site = row.state.name
  tools.visible = true
}

async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text)
    ElMessage.success('已复制')
  } catch {
    ElMessage.warning('浏览器不允许复制，请手动选择文本复制')
  }
}

const copy = () => copyText(tokenSnippet.value)

let timer = null
let stopSites = null
onMounted(() => {
  // 执行器上线、离线、等待接入时云端会推送，收到就刷新；连上时会先推一次，相当于首次加载。
  stopSites = onSitesChanged(() => {
    load({ silent: true })
    loadPending()
  })
  timer = setInterval(() => (now.value = Date.now()), 10000) // 只是让「已等待」的时间走起来
})
onUnmounted(() => {
  clearInterval(timer)
  stopSites?.()
})
</script>

<style scoped>
.pending {
  margin-bottom: 16px;
  padding: 12px 14px;
  border: 1px solid var(--el-color-primary-light-5);
  border-radius: 8px;
  background: var(--el-color-primary-light-9);
}
.pending-head {
  display: flex;
  gap: 12px;
  align-items: baseline;
  flex-wrap: wrap;
  margin-bottom: 8px;
}
.hint {
  margin-bottom: 12px;
}
/* 手机上操作列收窄，四个按钮折成两行，不用左右滑到最右边才能点。 */
:deep(.ops .cell) {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 12px;
}
:deep(.ops .el-button) {
  margin: 0;
}
</style>

