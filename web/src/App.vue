<template>
  <router-view v-if="route.meta.public" />
  <div v-else-if="session.user" class="shell" :class="{ mobile: shell.mobile, 'drawer-open': shell.drawerOpen, collapsed: !shell.mobile && shell.collapsed }">
    <div class="sidebar-slot">
      <Sidebar />
    </div>
    <div v-if="shell.mobile && shell.drawerOpen" class="backdrop" @click="closeDrawer" />
    <main class="main">
      <router-view v-slot="{ Component, route: r }">
        <component :is="Component" :key="r.params.id || r.path" />
      </router-view>
    </main>
  </div>
</template>

<script setup>
import { useRoute } from 'vue-router'
import { session } from './api'
import { closeDrawer, shell } from './shell'
import Sidebar from './components/Sidebar.vue'

const route = useRoute()
</script>

<style scoped>
.shell {
  display: flex;
  height: 100%;
  min-height: 0;
  background: var(--surface);
}
.sidebar-slot {
  flex-shrink: 0;
  width: var(--sidebar-width);
  overflow: hidden;
  transition: width 0.2s;
}
.shell.collapsed .sidebar-slot {
  width: 0;
}
.main {
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
  overflow: auto;
}
.shell.mobile .sidebar-slot {
  position: fixed;
  top: 0;
  bottom: 0;
  left: 0;
  z-index: 30;
  width: min(82vw, 300px);
  transform: translateX(-100%);
  transition: transform 0.2s;
}
.shell.mobile .sidebar-slot :deep(.sidebar) {
  width: 100%;
}
.shell.mobile.drawer-open .sidebar-slot {
  transform: none;
}
.backdrop {
  position: fixed;
  inset: 0;
  background: rgba(0, 0, 0, 0.35);
  z-index: 29;
}
</style>
