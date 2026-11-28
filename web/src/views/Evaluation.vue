<template>
  <div class="page">
    <div class="toolbar">
      <SidebarToggle />
      <h1 class="page-title">评估</h1>
      <el-select v-model="siteId" placeholder="全部站点" clearable size="small" class="site-select" @change="load">
        <el-option v-for="s in sites" :key="s.id" :label="s.name" :value="s.id" />
      </el-select>
      <span class="spacer" />
      <el-button size="small" tag="a" :href="csvUrl">导出 CSV</el-button>
    </div>
    <p class="muted intro">
      数据来自运维结案时的评价。没答对的原因决定下一步该补什么：缺工具就加工具，缺知识就补知识库，缺研发文档就请研发补文档。
    </p>

    <div v-if="summary" class="cards">
      <el-card shadow="never"><div class="num">{{ summary.total }}</div><div class="muted">已评价的 case</div></el-card>
      <el-card shadow="never"><div class="num ok">{{ pct(summary.correct) }}</div><div class="muted">答对（{{ summary.correct }}）</div></el-card>
      <el-card shadow="never"><div class="num warn">{{ pct(summary.partial) }}</div><div class="muted">部分对（{{ summary.partial }}）</div></el-card>
      <el-card shadow="never"><div class="num bad">{{ pct(summary.wrong) }}</div><div class="muted">答错（{{ summary.wrong }}）</div></el-card>
      <el-card shadow="never"><div class="num">{{ summary.avgToolCalls }}</div><div class="muted">平均工具调用</div></el-card>
      <el-card shadow="never"><div class="num">{{ formatSeconds(summary.avgSeconds) }}</div><div class="muted">平均用时</div></el-card>
    </div>

    <div v-if="summary" class="reasons">
      <span class="muted">没答对的原因：</span>
      <el-tag v-for="r in summary.reasons" :key="r.reason" :type="r.count ? 'danger' : 'info'" effect="plain">
        {{ r.reason }} {{ r.count }}
      </el-tag>
    </div>

    <el-table :data="rows" v-loading="loading" empty-text="还没有已评价的 case" @row-click="(row) => router.push(`/cases/${row.id}`)" row-class-name="clickable">
      <el-table-column prop="id" label="编号" width="70" />
      <el-table-column prop="site" label="站点" width="100" />
      <el-table-column prop="title" label="故障描述" min-width="180" show-overflow-tooltip />
      <el-table-column prop="rootCause" label="真实根因" min-width="160" show-overflow-tooltip />
      <el-table-column label="agent 结论" min-width="200" show-overflow-tooltip>
        <template #default="{ row }">{{ (row.conclusion || '').slice(0, 200) }}</template>
      </el-table-column>
      <el-table-column label="评价" width="80">
        <template #default="{ row }">
          <el-tag :type="ratingType[row.rating]" size="small">{{ ratingText[row.rating] }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column prop="toolCalls" label="工具调用" width="80" />
      <el-table-column label="用时" width="90">
        <template #default="{ row }">{{ formatSeconds(row.agentSeconds) }}</template>
      </el-table-column>
      <el-table-column prop="failureReason" label="没答对的原因" width="110" />
    </el-table>
  </div>
</template>

<script setup>
import { computed, onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { api, formatSeconds, ratingText, ratingType } from '../api'
import SidebarToggle from '../components/SidebarToggle.vue'

const router = useRouter()
const sites = ref([])
const siteId = ref(null)
const summary = ref(null)
const rows = ref([])
const loading = ref(false)
const csvUrl = computed(() => `/api/evaluation.csv${siteId.value ? `?siteId=${siteId.value}` : ''}`)

function pct(n) {
  const total = summary.value?.total || 0
  return total ? `${Math.round((n / total) * 100)}%` : '-'
}

async function load() {
  loading.value = true
  try {
    const data = await api.get(`/api/evaluation${siteId.value ? `?siteId=${siteId.value}` : ''}`)
    summary.value = data.summary
    rows.value = data.rows
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}

onMounted(async () => {
  sites.value = await api.get('/api/sites').catch(() => [])
  load()
})
</script>

<style scoped>
.intro {
  margin: -6px 0 16px;
}
.cards {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(150px, 1fr));
  gap: 12px;
  margin-bottom: 16px;
}
.num {
  font-size: 24px;
  font-weight: 600;
}
.num.ok {
  color: var(--el-color-success);
}
.num.warn {
  color: var(--el-color-warning);
}
.num.bad {
  color: var(--el-color-danger);
}
.site-select {
  width: 160px;
}
.reasons {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
  margin-bottom: 16px;
}

/* 手机：工具栏不折行（站点下拉框让出宽度），统计卡片三列、内边距收小，不用先滑过一整屏卡片才看到明细。 */
@media (max-width: 768px) {
  .toolbar {
    flex-wrap: nowrap;
    gap: 8px;
  }
  .page-title {
    flex-shrink: 0;
  }
  .site-select {
    flex: 0 1 160px;
    min-width: 0;
  }
  .toolbar .el-button {
    flex-shrink: 0;
  }
  .cards {
    grid-template-columns: repeat(3, minmax(0, 1fr));
    gap: 8px;
  }
  .cards :deep(.el-card__body) {
    padding: 10px 12px;
  }
  .num {
    font-size: 20px;
  }
}
</style>
