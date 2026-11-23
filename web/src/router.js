import { createRouter, createWebHistory } from 'vue-router'
import { session, loadSession } from './api'
import Login from './views/Login.vue'
import CasesLayout from './views/CasesLayout.vue'
import NewCase from './views/NewCase.vue'
import CaseChat from './views/CaseChat.vue'
import Evaluation from './views/Evaluation.vue'
import Sites from './views/Sites.vue'
import Users from './views/Users.vue'

export const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/login', component: Login, meta: { public: true } },
    { path: '/', redirect: '/cases' },
    {
      path: '/cases',
      component: CasesLayout,
      children: [
        { path: '', component: NewCase },
        { path: ':id', component: CaseChat, props: true },
      ],
    },
    { path: '/evaluation', component: Evaluation },
    { path: '/admin/sites', component: Sites, meta: { admin: true } },
    { path: '/admin/users', component: Users, meta: { admin: true } },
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
