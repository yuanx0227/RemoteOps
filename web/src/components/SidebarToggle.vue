<template>
  <button v-if="sidebarHidden" class="icon-button" type="button" aria-label="打开侧栏" title="打开侧栏" @click="toggleSidebar">
    <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true">
      <template v-if="shell.mobile"><path d="M4 7h16M4 12h16M4 17h10" /></template>
      <template v-else><rect x="3.5" y="4.5" width="17" height="15" rx="2.5" /><path d="M9 4.5v15" /></template>
    </svg>
  </button>
</template>

<script setup>
import { shell, sidebarHidden, toggleSidebar } from '../shell'
</script>
