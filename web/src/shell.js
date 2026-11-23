import { computed, reactive } from 'vue'

/**
 * 侧栏状态。电脑上可以收起（记在本地）；手机上是抽屉，默认关着。
 * 各页面顶部用 SidebarToggle 在侧栏看不见时显示打开按钮。
 */
const mobileQuery = window.matchMedia('(max-width: 768px)')

function readCollapsed() {
  try {
    return localStorage.getItem('remoteops-sidebar') === 'collapsed'
  } catch {
    return false
  }
}

export const shell = reactive({
  mobile: mobileQuery.matches,
  collapsed: readCollapsed(),
  drawerOpen: false,
})

mobileQuery.addEventListener('change', (e) => {
  shell.mobile = e.matches
  shell.drawerOpen = false
})

/** 侧栏当前看不见（手机上抽屉关着，或电脑上收起了）。 */
export const sidebarHidden = computed(() => (shell.mobile ? !shell.drawerOpen : shell.collapsed))

export function toggleSidebar() {
  if (shell.mobile) {
    shell.drawerOpen = !shell.drawerOpen
    return
  }
  shell.collapsed = !shell.collapsed
  try {
    localStorage.setItem('remoteops-sidebar', shell.collapsed ? 'collapsed' : 'open')
  } catch {
    // 存不了就只在本次生效。
  }
}

/** 手机上点了侧栏里的链接后收起抽屉。 */
export function closeDrawer() {
  shell.drawerOpen = false
}
