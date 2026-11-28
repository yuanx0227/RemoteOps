<template>
  <!-- renderMarkdown 已经禁用原始 HTML 并经过 DOMPurify 过滤，可以安全地用 v-html。 -->
  <div class="markdown" v-html="html" @click="onClick" />
</template>

<script setup>
import { computed } from 'vue'
import { ElMessage } from 'element-plus'
import { copyText, renderMarkdown } from '../markdown'

const props = defineProps({ text: { type: String, default: '' } })
const html = computed(() => renderMarkdown(props.text))

async function onClick(e) {
  const button = e.target.closest('[data-copy-code]')
  if (!button) return
  const code = button.closest('.md-code')?.querySelector('code')?.innerText ?? ''
  await copyText(code)
  ElMessage.success('已复制')
}
</script>

<style>
.markdown {
  line-height: 1.75;
  font-size: var(--fs-body);
  color: var(--text-body);
  word-break: break-word;
}
.markdown > :first-child {
  margin-top: 0;
}
.markdown > :last-child {
  margin-bottom: 0;
}
.markdown p,
.markdown ul,
.markdown ol,
.markdown blockquote,
.markdown .md-table,
.markdown .md-code {
  margin: 0 0 14px;
}
.markdown strong {
  font-weight: 600;
  color: var(--text-strong);
}
.markdown h1,
.markdown h2,
.markdown h3,
.markdown h4 {
  margin: 24px 0 8px;
  line-height: 1.4;
  font-weight: 600;
  color: var(--text-strong);
}
.markdown h1 { font-size: 20px; }
.markdown h2 { font-size: 18px; }
.markdown h3 { font-size: 17px; }
.markdown h4 { font-size: 16px; }
.markdown ul,
.markdown ol {
  padding-left: 24px;
}
.markdown li {
  margin: 6px 0;
}
.markdown li::marker {
  color: var(--text-muted);
}
.markdown li > p {
  margin: 0;
}
.markdown a {
  color: var(--el-color-primary);
  text-decoration: none;
}
.markdown a:hover {
  text-decoration: underline;
}
.markdown blockquote {
  padding: 2px 14px;
  border-left: 3px solid var(--border-strong);
  color: var(--text-muted);
}
.markdown hr {
  border: none;
  border-top: 1px solid var(--border);
  margin: 16px 0;
}
/* 行内代码：底色很浅、内边距小，夹在中文句子里不至于把一句话切碎。 */
.markdown :not(pre) > code {
  font-family: var(--mono);
  font-size: 0.875em;
  background: var(--code-inline-bg);
  padding: 0.1em 0.35em;
  margin: 0 0.1em;
  border-radius: 4px;
  /* 窄屏上长路径会折行，每一行都保留圆角和内边距。 */
  -webkit-box-decoration-break: clone;
  box-decoration-break: clone;
}
.markdown .md-table {
  overflow-x: auto;
}
.markdown table {
  border-collapse: collapse;
  font-size: 14px;
  min-width: 50%;
}
.markdown th,
.markdown td {
  border: 1px solid var(--border);
  padding: 6px 12px;
  text-align: left;
  vertical-align: top;
  /* 不在英文单词、时间、文件名中间断行（03:01:58、collector.log）；表格放不下就左右滑动。 */
  word-break: normal;
  overflow-wrap: normal;
}
.markdown th {
  background: var(--surface-muted);
  font-weight: 600;
}
.markdown .md-code {
  border: 1px solid var(--border);
  border-radius: 8px;
  overflow: hidden;
  background: var(--code-bg);
}
.markdown .md-code-head {
  display: flex;
  justify-content: space-between;
  align-items: center;
  padding: 4px 8px 4px 12px;
  font-size: 13px;
  color: var(--text-muted);
  background: var(--surface-muted);
  border-bottom: 1px solid var(--border);
}
.markdown .md-copy {
  border: none;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
  font-size: 13px;
  padding: 2px 6px;
  border-radius: 4px;
}
.markdown .md-copy:hover {
  background: var(--border);
  color: var(--text);
}
.markdown pre {
  margin: 0;
  padding: 12px 14px;
  overflow-x: auto;
  font-family: var(--mono);
  font-size: 13px;
  line-height: 1.6;
}
.markdown pre code.hljs {
  background: transparent;
  padding: 0;
}

/* 代码高亮配色（浅色，接近 GitHub）。 */
.hljs-comment, .hljs-quote { color: #6a737d; font-style: italic; }
.hljs-keyword, .hljs-selector-tag, .hljs-literal, .hljs-type { color: #d73a49; }
.hljs-string, .hljs-regexp, .hljs-addition { color: #032f62; }
.hljs-number, .hljs-built_in, .hljs-symbol { color: #005cc5; }
.hljs-title, .hljs-section, .hljs-function .hljs-title { color: #6f42c1; }
.hljs-attr, .hljs-attribute, .hljs-variable, .hljs-template-variable, .hljs-name, .hljs-tag { color: #22863a; }
.hljs-meta { color: #735c0f; }
.hljs-deletion { color: #b31d28; }

/* 深色（接近 GitHub Dark）。 */
html.dark .hljs-comment, html.dark .hljs-quote { color: #8b949e; }
html.dark .hljs-keyword, html.dark .hljs-selector-tag, html.dark .hljs-literal, html.dark .hljs-type { color: #ff7b72; }
html.dark .hljs-string, html.dark .hljs-regexp, html.dark .hljs-addition { color: #a5d6ff; }
html.dark .hljs-number, html.dark .hljs-built_in, html.dark .hljs-symbol { color: #79c0ff; }
html.dark .hljs-title, html.dark .hljs-section, html.dark .hljs-function .hljs-title { color: #d2a8ff; }
html.dark .hljs-attr, html.dark .hljs-attribute, html.dark .hljs-variable, html.dark .hljs-template-variable, html.dark .hljs-name, html.dark .hljs-tag { color: #7ee787; }
html.dark .hljs-meta { color: #e3b341; }
html.dark .hljs-deletion { color: #ffa198; }
</style>
