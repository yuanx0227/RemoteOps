import { createRouter, createWebHistory } from 'vue-router'
import { session, loadSession } from './api'
import Login from './views/Login.vue'
import NewCase from './views/NewCase.vue'
import CaseChat from './views/CaseChat.vue'
import Evaluation from './views/Evaluation.vue'
import Settings from './views/Settings.vue'
import Memories from './views/Memories.vue'

export const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/login', component: Login, meta: { public: true } },
    { path: '/', redirect: '/cases' },
    { path: '/cases', component: NewCase },
    { path: '/cases/:id', component: CaseChat, props: true },
    { path: '/evaluation', component: Evaluation },
    { path: '/memories', component: Memories },
    { path: '/settings', component: Settings, meta: { admin: true } },
    // 旧地址：站点管理、账号管理合并成了「站点与账号」。
    { path: '/admin/sites', redirect: '/settings' },
    { path: '/admin/users', redirect: { path: '/settings', query: { tab: 'users' } } },
    { path: '/:pathMatch(.*)*', redirect: '/cases' },
  ],
})

router.beforeEach(async (to) => {
  if (!session.loaded) await loadSession()
  if (to.meta.public) return true
  if (!session.user) return { path: '/login', query: { redirect: to.fullPath } }
  if (to.meta.admin && !session.user.isAdmin) return '/cases'
  return true
})
