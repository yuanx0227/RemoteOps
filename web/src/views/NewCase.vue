<template>
  <div class="new-case">
    <header class="head">
      <SidebarToggle />
    </header>

    <div class="body">
      <h1 class="title">要排查什么问题？</h1>
      <div class="composer-wrap">
        <Composer ref="composer" v-model="question" v-model:attachments="attachments" :sending="sending" autofocus placeholder="随心输入"
          :allow-images="!!selectedSite?.imageInput" :allow-files="!!selectedSite?.fileInput" @send="submit">
          <template #left>
            <el-dropdown trigger="click" placement="top-start" :disabled="caseStore.sites.length === 0" @command="(id) => (siteId = id)">
              <button type="button" class="site-chip" :class="{ empty: !selectedSite }">
                <span v-if="selectedSite" class="dot" :class="{ online: selectedSite.online }" />
                <span class="site-name">{{ selectedSite ? selectedSite.name : caseStore.sites.length ? '选择站点' : '还没有站点' }}</span>
                <el-icon :size="12"><ArrowDown /></el-icon>
              </button>
              <template #dropdown>
                <el-dropdown-menu>
                  <el-dropdown-item v-for="s in caseStore.sites" :key="s.id" :command="s.id">
                    <span class="site-option">
                      <span class="dot" :class="{ online: s.online }" />
                      <span class="site-option-name">{{ s.name }}</span>
                      <span class="site-option-state">{{ s.online ? '在线' : '离线' }}</span>
                      <el-icon v-if="s.id === siteId"><Check /></el-icon>
                    </span>
                  </el-dropdown-item>
                </el-dropdown-menu>
              </template>
            </el-dropdown>
          </template>
        </Composer>
        <p v-if="selectedSite && !selectedSite.online" class="offline-note">
          {{ selectedSite.name }} 的执行器离线{{ selectedSite.hasRepo ? '，只能读源码和知识库' : '' }}
        </p>
      </div>
    </div>
  </div>
</template>

<script setup>
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { ArrowDown, Check } from '@element-plus/icons-vue'
import { api } from '../api'
import { caseStore, loadCases, loadSites } from '../caseStore'
import Composer from '../components/Composer.vue'
import { attachmentBody } from '../attachments'
import SidebarToggle from '../components/SidebarToggle.vue'

const route = useRoute()
const router = useRouter()
const composer = ref(null)
const siteId = ref(null)
const question = ref('')
const attachments = ref([])
const sending = ref(false)
const selectedSite = computed(() => caseStore.sites.find((s) => s.id === siteId.value))

async function submit() {
  if (!siteId.value) return ElMessage.warning('先选择要排查的站点')
  if (!question.value.trim() && !attachments.value.length) return
  sending.value = true
  try {
    const { id } = await api.post('/api/cases', { siteId: siteId.value, question: question.value, ...attachmentBody(attachments.value) })
    question.value = ''
    attachments.value = []
    loadCases({ silent: true }).catch(() => {})
    router.push(`/cases/${id}`)
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    sending.value = false
  }
}

onMounted(async () => {
  try {
    const sites = caseStore.sites.length ? caseStore.sites : await loadSites()
    if (pickSiteFromQuery()) return
    // 只有一个站点时直接选上；有多个时，如果只有一个在线就选它。
    if (sites.length === 1) siteId.value = sites[0].id
    else if (sites.filter((s) => s.online).length === 1) siteId.value = sites.find((s) => s.online).id
  } catch (e) {
    ElMessage.error(e.message)
  }
})

// 侧栏站点分组上的「+」带着 ?site=站点 ID 进来，直接选上这个站点。已经在这个页面时只是 query 变了，组件不会重建，所以要监听。
function pickSiteFromQuery() {
  const id = Number(route.query.site)
  if (!id || !caseStore.sites.some((s) => s.id === id)) return false
  siteId.value = id
  return true
}

watch(() => route.query.site, () => {
  if (pickSiteFromQuery()) nextTick(() => composer.value?.focus())
})
</script>

<style scoped>
.new-case {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
}
.head {
  display: flex;
  align-items: center;
  min-height: 52px;
  padding: 10px 12px;
}
.body {
  flex: 1;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  padding: 0 24px 15vh;
  min-height: 0;
}
.title {
  font-size: 26px;
  font-weight: 600;
  margin: 0 0 24px;
  text-align: center;
}
.composer-wrap {
  width: 100%;
  max-width: 720px;
}
.site-chip {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  max-width: 220px;
  height: 30px;
  padding: 0 10px;
  border: 1px solid var(--border);
  border-radius: 999px;
  background: transparent;
  color: var(--text-secondary);
  font: inherit;
  font-size: 13px;
  cursor: pointer;
}
.site-chip:hover {
  background: var(--hover);
  color: var(--text);
}
.site-chip.empty {
  color: var(--text-muted);
}
.site-name {
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--text-muted);
  flex-shrink: 0;
}
.dot.online {
  background: var(--online);
}
.site-option {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 180px;
}
.site-option-name {
  flex: 1;
}
.site-option-state {
  font-size: 13px;
  color: var(--text-muted);
}
.offline-note {
  margin: 8px 4px 0;
  font-size: 13px;
  color: var(--text-muted);
}

/* 手机：标题留在中间，输入框放到底部，方便单手输入。 */
@media (max-width: 768px) {
  .head {
    min-height: 48px;
    padding: 8px;
  }
  .body {
    justify-content: flex-end;
    padding: 0 12px 12px;
  }
  .title {
    flex: 1;
    display: flex;
    align-items: center;
    justify-content: center;
    font-size: 20px;
    margin: 0;
  }
}
</style>
