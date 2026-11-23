<template>
  <div class="page">
    <div class="toolbar">
      <h1 class="page-title">排查</h1>
      <el-radio-group v-model="filter.status" size="small" @change="load">
        <el-radio-button value="open">进行中</el-radio-button>
        <el-radio-button value="closed">已结案</el-radio-button>
        <el-radio-button value="">全部</el-radio-button>
      </el-radio-group>
      <el-select v-model="filter.siteId" placeholder="全部站点" clearable size="small" style="width: 160px" @change="load">
        <el-option v-for="s in sites" :key="s.id" :label="s.name" :value="s.id" />
      </el-select>
      <el-checkbox v-model="filter.mine" size="small" @change="load">只看我的</el-checkbox>
      <span class="spacer" />
      <el-button type="primary" @click="openCreate">新建排查</el-button>
    </div>

    <el-table :data="cases" v-loading="loading" @row-click="(row) => router.push(`/cases/${row.id}`)" row-class-name="clickable" empty-text="还没有排查记录">
      <el-table-column prop="id" label="编号" width="70" />
      <el-table-column label="站点" width="120">
        <template #default="{ row }">{{ row.site.name }}</template>
      </el-table-column>
      <el-table-column prop="title" label="问题" min-width="240" show-overflow-tooltip />
      <el-table-column label="状态" width="100">
        <template #default="{ row }">
          <el-tag v-if="row.running" type="primary" size="small">排查中</el-tag>
          <el-tag v-else-if="row.status === 'open'" type="info" size="small">进行中</el-tag>
          <el-tag v-else :type="ratingType[row.rating] || 'info'" size="small">{{ row.rating ? ratingText[row.rating] : '已关闭' }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column prop="user" label="发起人" width="100" />
      <el-table-column prop="toolCalls" label="工具调用" width="90" />
      <el-table-column label="更新时间" width="170">
        <template #default="{ row }">{{ formatTime(row.updatedAt) }}</template>
      </el-table-column>
    </el-table>

    <el-dialog v-model="create.visible" title="新建排查" width="560px">
      <el-form label-position="top" @submit.prevent>
        <el-form-item label="站点">
          <el-select v-model="create.siteId" placeholder="选择站点" filterable style="width: 100%">
            <el-option v-for="s in sites" :key="s.id" :label="s.name" :value="s.id">
              <span>{{ s.name }}</span>
              <span class="muted" style="float: right">
                {{ s.online ? '在线' : '离线' }}{{ s.hasRepo ? ' · 可读代码' : '' }}
              </span>
            </el-option>
          </el-select>
        </el-form-item>
        <el-form-item label="问题描述（把客户或现场的原话写进来，不需要额外提示）">
          <el-input v-model="create.question" type="textarea" :rows="5"
            placeholder="例如：2号线好几个温湿度传感器数据不刷新了 / 报错 E1023 是什么意思 / 过磅流程卡在回皮这一步" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="create.visible = false">取消</el-button>
        <el-button type="primary" :loading="create.loading" @click="submit">开始排查</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { api, formatTime, ratingText, ratingType } from '../api'

const router = useRouter()
const cases = ref([])
const sites = ref([])
const loading = ref(false)
const filter = reactive({ status: 'open', siteId: null, mine: false })
const create = reactive({ visible: false, siteId: null, question: '', loading: false })

async function load() {
  loading.value = true
  try {
    const q = new URLSearchParams()
    if (filter.status) q.set('status', filter.status)
    if (filter.siteId) q.set('siteId', filter.siteId)
    if (filter.mine) q.set('mine', 'true')
    cases.value = await api.get(`/api/cases?${q}`)
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}

async function openCreate() {
  sites.value = await api.get('/api/sites')
  Object.assign(create, { visible: true, question: '', loading: false })
  if (!create.siteId && sites.value.length === 1) create.siteId = sites.value[0].id
}

async function submit() {
  if (!create.siteId) return ElMessage.warning('请选择站点')
  if (!create.question.trim()) return ElMessage.warning('请描述问题')
  create.loading = true
  try {
    const { id } = await api.post('/api/cases', { siteId: create.siteId, question: create.question })
    create.visible = false
    router.push(`/cases/${id}`)
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    create.loading = false
  }
}

onMounted(async () => {
  sites.value = await api.get('/api/sites').catch(() => [])
  load()
})
</script>
