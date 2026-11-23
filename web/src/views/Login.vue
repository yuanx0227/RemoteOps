<template>
  <div class="login-page">
    <ThemeSwitch class="corner" />
    <el-card class="login-card" shadow="never">
      <h2>RemoteOps 远程运维</h2>
      <el-form @submit.prevent="login">
        <el-form-item>
          <el-input v-model="username" placeholder="用户名" size="large" autocomplete="username" />
        </el-form-item>
        <el-form-item>
          <el-input v-model="password" type="password" placeholder="密码" size="large" show-password autocomplete="current-password" />
        </el-form-item>
        <el-button type="primary" size="large" native-type="submit" :loading="loading" class="full">登录</el-button>
      </el-form>
    </el-card>
  </div>
</template>

<script setup>
import { ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { api, session } from '../api'
import ThemeSwitch from '../components/ThemeSwitch.vue'

const route = useRoute()
const router = useRouter()
const username = ref('')
const password = ref('')
const loading = ref(false)

async function login() {
  if (!username.value || !password.value) return
  loading.value = true
  try {
    session.user = await api.post('/api/auth/login', { username: username.value, password: password.value })
    session.loaded = true
    router.push(route.query.redirect || '/cases')
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}
</script>

<style scoped>
.login-page {
  min-height: 100%;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 16px;
  box-sizing: border-box;
}
.login-card {
  width: 100%;
  max-width: 380px;
}
h2 {
  margin: 0 0 20px;
}
.corner {
  position: fixed;
  top: 12px;
  right: 12px;
}
.full {
  width: 100%;
}
</style>
