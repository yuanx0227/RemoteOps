<template>
  <router-view v-if="route.meta.public" />
  <el-container v-else-if="session.user" class="layout">
    <el-header class="header">
      <div class="brand" @click="router.push('/cases')">RemoteOps<span class="brand-sub"> 远程运维</span></div>
      <el-menu mode="horizontal" :default-active="active" router :ellipsis="narrow" class="menu">
        <el-menu-item index="/cases">排查</el-menu-item>
        <el-menu-item index="/evaluation">评估</el-menu-item>
        <el-menu-item v-if="session.user.isAdmin" index="/admin/sites">站点管理</el-menu-item>
        <el-menu-item v-if="session.user.isAdmin" index="/admin/users">账号管理</el-menu-item>
      </el-menu>
      <el-dropdown @command="onCommand">
        <span class="user">{{ session.user.displayName }} ▾</span>
        <template #dropdown>
          <el-dropdown-menu>
            <el-dropdown-item command="password">修改密码</el-dropdown-item>
            <el-dropdown-item command="logout" divided>退出登录</el-dropdown-item>
          </el-dropdown-menu>
        </template>
      </el-dropdown>
    </el-header>
    <el-main class="main">
      <router-view />
    </el-main>

    <el-dialog v-model="pwd.visible" title="修改密码" width="400px">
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
  </el-container>
</template>

<script setup>
import { computed, onBeforeUnmount, reactive, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { api, session } from './api'

const route = useRoute()
const router = useRouter()
const active = computed(() => (route.path.startsWith('/cases') ? '/cases' : route.path))
const pwd = reactive({ visible: false, old: '', new1: '', new2: '' })

// 窄屏时菜单放不下，收进「…」里。
const narrowQuery = window.matchMedia('(max-width: 768px)')
const narrow = ref(narrowQuery.matches)
const onNarrowChange = (e) => (narrow.value = e.matches)
narrowQuery.addEventListener('change', onNarrowChange)
onBeforeUnmount(() => narrowQuery.removeEventListener('change', onNarrowChange))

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
</script>

<style scoped>
.layout {
  height: 100%;
}
.header {
  display: flex;
  align-items: center;
  gap: 24px;
  height: var(--header-height);
  background: var(--surface);
  border-bottom: 1px solid var(--border);
  padding: 0 20px;
}
.menu :deep(.el-menu-item) {
  height: calc(var(--header-height) - 1px);
}
.brand {
  font-weight: 700;
  font-size: 16px;
  color: #303133;
  cursor: pointer;
  white-space: nowrap;
}
.menu {
  flex: 1;
  border-bottom: none;
  min-width: 0;
}
.user {
  cursor: pointer;
  color: #606266;
  white-space: nowrap;
}
.main {
  padding: 0;
  height: calc(100% - var(--header-height));
  overflow: auto;
}
@media (max-width: 768px) {
  .header {
    gap: 8px;
    padding: 0 8px 0 12px;
  }
  .brand-sub {
    display: none;
  }
}
</style>
