<template>
  <div class="page">
    <div class="toolbar">
      <h1 class="page-title">账号管理</h1>
      <span class="spacer" />
      <el-button type="primary" @click="openEdit(null)">新建账号</el-button>
    </div>
    <p class="muted intro">管理员可以访问所有站点；其他运维只能访问分配给自己的站点。agent 提出的变更（例如重启服务），只有管理员和「可批准变更」的运维能确认执行。</p>

    <el-table :data="users" v-loading="loading">
      <el-table-column prop="username" label="用户名" width="140" />
      <el-table-column prop="displayName" label="姓名" width="120" />
      <el-table-column label="角色" width="150">
        <template #default="{ row }">
          <el-tag v-if="row.isAdmin" size="small">管理员</el-tag>
          <template v-else>
            <span class="muted">运维</span>
            <el-tag v-if="row.canApproveChanges" size="small" type="warning" effect="plain" class="role-tag">可批准变更</el-tag>
          </template>
        </template>
      </el-table-column>
      <el-table-column label="状态" width="80">
        <template #default="{ row }">
          <el-tag :type="row.disabled ? 'danger' : 'success'" size="small">{{ row.disabled ? '已禁用' : '正常' }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="可访问的站点" min-width="200">
        <template #default="{ row }">
          <span v-if="row.isAdmin" class="muted">全部</span>
          <el-tag v-for="id in row.siteIds" v-else :key="id" size="small" effect="plain" class="site-tag">{{ siteName(id) }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="操作" width="90">
        <template #default="{ row }">
          <el-button link type="primary" @click="openEdit(row)">编辑</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-dialog v-model="edit.visible" :title="edit.id ? '编辑账号' : '新建账号'" width="520px">
      <el-form label-width="100px" @submit.prevent>
        <el-form-item label="用户名" required>
          <el-input v-model="form.username" :disabled="!!edit.id" placeholder="登录用，字母或数字" />
        </el-form-item>
        <el-form-item label="姓名"><el-input v-model="form.displayName" /></el-form-item>
        <el-form-item :label="edit.id ? '重置密码' : '密码'" :required="!edit.id">
          <el-input v-model="form.password" type="password" show-password :placeholder="edit.id ? '留空表示不修改' : '至少 8 位'" />
        </el-form-item>
        <el-form-item label="管理员"><el-switch v-model="form.isAdmin" /></el-form-item>
        <el-form-item v-if="!form.isAdmin" label="可批准变更">
          <el-switch v-model="form.canApproveChanges" />
          <span class="muted switch-hint">能确认执行 agent 提出的变更（限可访问的站点）</span>
        </el-form-item>
        <el-form-item v-if="edit.id" label="禁用"><el-switch v-model="form.disabled" /></el-form-item>
        <el-form-item v-if="!form.isAdmin" label="站点">
          <el-select v-model="form.siteIds" multiple filterable placeholder="选择可以访问的站点" style="width: 100%">
            <el-option v-for="s in sites" :key="s.state.id" :label="s.state.name" :value="s.state.id" />
          </el-select>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="edit.visible = false">取消</el-button>
        <el-button type="primary" @click="save">保存</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { onMounted, reactive, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { api } from '../api'

const users = ref([])
const sites = ref([])
const loading = ref(false)
const edit = reactive({ visible: false, id: null })
const form = reactive({})

function siteName(id) {
  return sites.value.find((s) => s.state.id === id)?.state.name || id
}

async function load() {
  loading.value = true
  try {
    ;[users.value, sites.value] = await Promise.all([api.get('/api/admin/users'), api.get('/api/admin/sites')])
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}

function openEdit(row) {
  Object.assign(form, {
    username: row?.username || '',
    displayName: row?.displayName || '',
    password: '',
    isAdmin: row?.isAdmin || false,
    canApproveChanges: row?.canApproveChanges || false,
    disabled: row?.disabled || false,
    siteIds: [...(row?.siteIds || [])],
  })
  Object.assign(edit, { visible: true, id: row?.id ?? null })
}

async function save() {
  try {
    if (edit.id) {
      await api.put(`/api/admin/users/${edit.id}`, form)
    } else {
      await api.post('/api/admin/users', form)
    }
    edit.visible = false
    ElMessage.success('已保存')
    load()
  } catch (e) {
    ElMessage.error(e.message)
  }
}

onMounted(load)
</script>

<style scoped>
.intro {
  margin: -6px 0 16px;
}
.site-tag {
  margin-right: 4px;
}
.role-tag {
  margin-left: 6px;
}
.switch-hint {
  margin-left: 10px;
  font-size: 12px;
}
</style>
