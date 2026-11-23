<template>
  <div class="settings">
    <header class="page-head">
      <SidebarToggle />
      <h1 class="page-title">站点与账号</h1>
    </header>
    <el-tabs v-model="tab" class="tabs" @tab-change="onTab">
      <el-tab-pane label="站点" name="sites" lazy><Sites /></el-tab-pane>
      <el-tab-pane label="账号" name="users" lazy><Users /></el-tab-pane>
    </el-tabs>
  </div>
</template>

<script setup>
import { ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import SidebarToggle from '../components/SidebarToggle.vue'
import Sites from './Sites.vue'
import Users from './Users.vue'

const route = useRoute()
const router = useRouter()
const tab = ref(route.query.tab === 'users' ? 'users' : 'sites')

// 把当前标签记在地址里，刷新后还停在原来的标签。
function onTab(name) {
  router.replace({ query: name === 'users' ? { tab: 'users' } : {} })
}
</script>

<style scoped>
.settings {
  max-width: 1200px;
  width: 100%;
  margin: 0 auto;
  padding: 12px 16px 24px;
}
.page-head {
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 36px;
}
.tabs :deep(.page) {
  padding: 4px 0 0;
}
/* 子页面自己的标题和这里的标签重复，隐藏掉。 */
.tabs :deep(.page-title) {
  display: none;
}
</style>
