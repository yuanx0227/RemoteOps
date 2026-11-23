<template>
  <div class="page">
    <div class="toolbar">
      <h1 class="page-title">站点管理</h1>
      <span class="spacer" />
      <el-button @click="load">刷新</el-button>
      <el-button @click="showKey">审批公钥</el-button>
      <el-button type="primary" @click="openEdit(null)">新建站点</el-button>
    </div>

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
          <el-tooltip v-if="changeState[row.state.changes]" :content="changeState[row.state.changes].tip" placement="top">
            <el-tag :type="changeState[row.state.changes].type" size="small" effect="plain">{{ changeState[row.state.changes].text }}</el-tag>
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
      <el-table-column label="操作" width="230" fixed="right">
        <template #default="{ row }">
          <el-button link type="primary" @click="openEdit(row)">编辑</el-button>
          <el-button link type="primary" @click="showTools(row)">工具</el-button>
          <el-button link type="danger" @click="resetToken(row)">重置令牌</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-dialog v-model="edit.visible" :title="edit.id ? '编辑站点' : '新建站点'" width="640px" top="6vh">
      <el-form label-width="110px" @submit.prevent>
        <el-divider content-position="left">基本信息</el-divider>
        <el-form-item label="站点标识" required>
          <el-input v-model="form.siteId" placeholder="字母、数字、短横线，例如 site-a；要和执行器配置里的 siteId 一致" />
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
      </el-form>
      <template #footer>
        <el-button @click="edit.visible = false">取消</el-button>
        <el-button type="primary" :loading="edit.saving" @click="save">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="token.visible" title="执行器令牌" width="600px">
      <el-alert type="warning" :closable="false" show-icon title="令牌只显示这一次，请马上填进现场执行器的 executor.json。" />
      <pre class="mono" style="margin-top: 12px">{{ tokenSnippet }}</pre>
      <template #footer>
        <el-button @click="copy">复制</el-button>
        <el-button type="primary" @click="token.visible = false">我已保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="key.visible" title="审批公钥" width="640px">
      <p class="key-intro">
        运维在 Web 端确认变更后，云端用私钥签名，现场执行器用这把公钥验证，验证不过就不执行。
        要在某个站点启用变更（重启服务），把下面这行填进它的 executor.json 的 <code>changes</code> 里，
        再配置 <code>restartableServices</code>（允许重启哪些服务、前置条件），然后重启执行器。
      </p>
      <pre class="mono key-snippet">{{ keySnippet }}</pre>
      <p class="muted">公钥指纹 {{ key.fingerprint }}。执行器连上后，「变更」一列显示「已启用」才表示两边一致。</p>
      <template #footer>
        <el-button @click="copyText(keySnippet)">复制</el-button>
        <el-button type="primary" @click="key.visible = false">关闭</el-button>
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
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api } from '../api'

const sites = ref([])
const loading = ref(false)
const edit = reactive({ visible: false, id: null, saving: false })
const form = reactive({})
const token = reactive({ visible: false, siteId: '', value: '' })
const tools = reactive({ visible: false, site: '', list: [] })
const key = reactive({ visible: false, publicKey: '', fingerprint: '' })
const keySnippet = computed(() => `"approvalPublicKey": "${key.publicKey}",`)

const changeState = {
  enabled: { text: '已启用', type: 'success', tip: '执行器配置了审批公钥和可重启的服务，agent 可以提出变更，运维确认后执行' },
  off: { text: '未启用', type: 'info', tip: '执行器的 executor.json 里没有配置 changes，只能只读排查' },
  mismatch: { text: '公钥不一致', type: 'danger', tip: '执行器配置的审批公钥和云端不一致，变更不会下发。点「审批公钥」复制正确的公钥' },
}

const tokenSnippet = computed(() =>
  `"siteId": "${token.siteId}",\n"token": "${token.value}",\n"cloudUrl": "${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}/ws/executor"`)

async function load() {
  loading.value = true
  try {
    sites.value = await api.get('/api/admin/sites')
  } catch (e) {
    ElMessage.error(e.message)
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
    await ElMessageBox.confirm(`重置后，${row.state.name} 现场执行器的旧令牌立即失效，需要把新令牌填进 executor.json 并重启执行器。确定重置吗？`, '重置令牌', { type: 'warning' })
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

async function showTools(row) {
  tools.list = await api.get(`/api/sites/${row.state.id}/tools`)
  tools.site = row.state.name
  tools.visible = true
}

async function showKey() {
  try {
    Object.assign(key, await api.get('/api/admin/approval-key'), { visible: true })
  } catch (e) {
    ElMessage.error(e.message)
  }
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

onMounted(load)
</script>

<style scoped>
.key-intro {
  margin: 0 0 12px;
  line-height: 1.7;
}
.key-snippet {
  white-space: pre-wrap;
  word-break: break-all;
}
</style>
