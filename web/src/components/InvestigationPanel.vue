<script setup lang="ts">
import { locale, messageRef, t } from '../i18n'
import { formatDateTime as at, formatEvidenceText } from '../time'
import {
  formatEvidenceFact,
  formatEvidenceTitle,
  formatInvestigationText,
} from '../evidencePresentation'
import SidePanel from './SidePanel.vue'
import InvestigationAdvicePanel from './InvestigationAdvicePanel.vue'
import type { InvestigationAdvice } from '../investigationAdvice'
import ActionProposalPanel from './ActionProposalPanel.vue'
import { computed, onMounted, onUnmounted, ref, useId } from 'vue'
import { ApiError, downloadDocument, request } from '../api'
import { useSession } from '../stores/session'

const session = useSession()
const props = defineProps<{ alarmId: string; pointCode?: string }>()
const proposalPanel = ref<InstanceType<typeof ActionProposalPanel>>()
const proposalBusy = computed(() => !!proposalPanel.value?.busy)
const proposalDirty = computed(() => !!proposalPanel.value?.dirty)
defineExpose({ busy: proposalBusy, dirty: proposalDirty })
type Evidence = {
  id: string
  kind: string
  resourceId?: string
  versionId?: string | null
  chunkId?: string | null
  sha256?: string
  title: string
  facts: string[]
  retrievedAt: string
  documentLocation?: {
    versionNumber: number
    section: string
    startLine: number
    endLine: number
    startPage?: number | null
    endPage?: number | null
    printedPageLabel?: string | null
    parserVersion: string
    isAssetSpecific: boolean
    downloadPath: string
  } | null
  derivedTrend?: {
    algorithmVersion: string
    change?: { from: string; to: string } | null
    samples: {
      id: string
      effectiveAt: string
      value: number | null
      quality: string
      sourceVersion: number | null
      pointVersion: number | null
      mappingVersion: number
    }[]
  } | null
}
type Statement = { text: string; evidenceIds: string[] }
type PointStatus = {
  pointId: string
  code: string
  unit: string
  sourceKind: string | null
  currentTrust: string
  currentAnomaly: string
  reasons: string[]
  observation: {
    value: number | null
    quality: string
    effectiveAt: string
    receivedAt: string
    timestampOrigin: string
  } | null
  health: { state: string; isCurrent: boolean } | null
  windows: {
    kind: string
    from: string
    to: string
    retrievedAt: string
    trust: string
    goodCount: number
    badCount: number
    uncertainCount: number
    hasGap: boolean
  }[]
}
type Assessment = {
  asOf: string
  dataTrust: string
  anomalyEvidence: string
  uninspectedPointCount: number
  points: PointStatus[]
  evidenceIds: string[]
}
type Answer = {
  summary: string
  analysis?: Statement[]
  observations: Statement[]
  hypotheses: (Statement & {
    support: string
    verification: string
    basis?: string
    limitations?: string
  })[]
  nextChecks: (Statement & { record?: string; completion?: string; escalation?: string })[]
  missingInformation: string[]
}
type Run = {
  language?: 'zh-CN' | 'en'
  triggerMode?: 'Manual' | 'Proactive'
  proactiveCandidateEventId?: string | null
  initiatedBy?: string | null
  id: string
  assetId: string
  status: string
  createdAt: string
  completedAt: string | null
  provider: string
  model: string
  simulated: boolean
  failureCode: string | null
  result: Answer | InvestigationAdvice | null
  evidence: Evidence[]
  warnings: string[]
  modelRounds?: number
  toolCalls?: number
  inputTokens?: number
  outputTokens?: number
  assessment?: Assessment | null
  runRecord?: {
    leaseAttempt?: number
    usage: {
      source: string
      complete: boolean
      actualInputTokens: number | null
      actualOutputTokens: number | null
      reportedInputTokens: number
      reportedOutputTokens: number
      unknownAttempts: number
    }
  } | null
}
const runs = ref<Run[]>([]),
  selectedId = ref(''),
  busy = ref(false),
  error = messageRef()
const loadingRuns = ref(true)
const actionError = messageRef()
const capabilitiesError = messageRef()
const recommendationPrefix = useId() + '-recommendation-'
const taskListId = recommendationPrefix + 'list'
function focusTaskList() {
  document.getElementById(taskListId)?.focus()
}
function focusRecommendation(id: string) {
  const task = document.getElementById(recommendationPrefix + id)
  if (task instanceof HTMLDetailsElement) {
    task.open = true
    task.querySelector('summary')?.focus()
  }
}
const capabilities = ref<{ model: string; externalData: boolean } | null>(null)
const expanded = ref<Evidence | null>(null),
  evidenceError = messageRef(),
  downloadError = messageRef(),
  downloadingEvidence = ref(false)
const now = ref(Date.now())
const elapsed = computed(() =>
  selected.value
    ? Math.max(0, Math.floor((now.value - Date.parse(selected.value.createdAt)) / 1000))
    : 0,
)
const selected = computed(() => runs.value.find((run) => run.id === selectedId.value) ?? null)
const advice = computed(() => {
  const result = selected.value?.result
  return result && 'schemaVersion' in result && result.schemaVersion === '3'
    ? (result as InvestigationAdvice)
    : null
})
const observedAlarmPoint = computed(() =>
  selected.value?.assessment?.points.find(
    (point) => point.code === props.pointCode && point.observation?.value != null,
  ),
)
const alarmEventTrend = computed(() => {
  const pointId = observedAlarmPoint.value?.pointId
  if (!pointId) return undefined
  return selected.value?.evidence.find(
    (item) =>
      item.kind === 'EventDerivedTrend' && item.resourceId === pointId && item.derivedTrend?.change,
  )
})
const nextRecommendation = computed(() => {
  const result = advice.value
  if (!result) return undefined
  if (result.recommendations.length === 1) return result.recommendations[0]
  const relatedIds = new Set(
    result.gaps
      .filter((gap) => result.blockingGapIds.includes(gap.id))
      .flatMap((gap) => gap.resolutionRecommendationIds),
  )
  return relatedIds.size === 1
    ? result.recommendations.find((item) => relatedIds.has(item.id))
    : undefined
})
const taskKinds = computed<Record<string, string>>(() => ({
  Inspect: t('现场核查'),
  VerifyMeasurement: t('测量核验'),
  CollectEvidence: t('补充证据'),
  ReviewProcedure: t('规程复核'),
  Monitor: t('跟踪观察'),
  Escalate: t('提交复核'),
}))
const legacyResult = computed(() =>
  advice.value ? null : (selected.value?.result as Answer | null),
)
const subjects = computed(
  () =>
    selected.value?.evidence
      .filter((x) => x.resourceId)
      .map((x) => ({ ref: x.resourceId!, label: formatEvidenceTitle(x) })) ?? [],
)

const evidenceGroups = computed(() => {
  const categories = [
    { label: t('告警与事件'), kinds: ['Alarm', 'AlarmHistory', 'TriggerReading'] },
    {
      label: t('测量与趋势'),
      kinds: [
        'PointStatus',
        'EventReadings',
        'RecoveryReadings',
        'EventTrend',
        'RecoveryTrend',
        'Trend',
        'EventDerivedTrend',
        'CurrentDerivedTrend',
        'RelatedTrend',
        'RelatedComparison',
      ],
    },
    { label: t('设备与维护资料'), kinds: ['Asset', 'Maintenance'] },
    { label: t('参考文档'), kinds: ['Document'] },
    { label: t('取证评估与限制'), kinds: ['Assessment', 'DataQuality'] },
  ].map((category) => ({ ...category, items: [] as Evidence[] }))
  const other = { label: t('其他证据'), items: [] as Evidence[] }
  for (const item of selected.value?.evidence ?? []) {
    const category = categories.find(({ kinds }) => kinds.includes(item.kind)) ?? other
    category.items.push(item)
  }
  return [...categories, other].filter(({ items }) => items.length)
})

function evidenceText(value: string) {
  return formatInvestigationText(value, selected.value?.evidence ?? [])
}
const trustLabels = computed<Record<string, string>>(() => ({
  Trusted: t('可信'),
  Partial: t('部分可信'),
  Unverifiable: t('不可验证'),
}))
const anomalyLabels = computed<Record<string, string>>(() => ({
  Present: t('存在'),
  NotFound: t('未发现'),
  Insufficient: t('证据不足'),
}))
const reasonLabels = computed<Record<string, string>>(() => ({
  ConfigurationUnverified: t('当前配置身份未核实'),
  ConfigurationVersionUnverified: t('读数的来源／测点版本未知或已变化'),
  ObservationUnavailable: t('原始观测不可查询'),
  QualityUntrusted: t('观测质量不可信'),
  ObservationUntrusted: t('观测存在可信度限制'),
  AfterAsOf: t('观测晚于取证截止'),
  StaleObservation: t('观测已陈旧'),
  ObservationTimeUnknown: t('仅有接收时间，观测时间未知'),
  MappingChanged: t('读数与当前映射不一致'),
  SourceHealthUnverified: t('来源健康缺失、过期或版本不一致'),
  SourceNotConnected: t('来源未连接'),
  SamplingContractUnknown: t('采样契约未知'),
  SilenceDoesNotProveFailure: t('按变化通知的静默不证明故障'),
  NoApplicableThreshold: t('缺少适用的启用阈值'),
  ThresholdComparisonOnly: t('仅比较当前值与启用阈值，不确认持续超限'),
  ThresholdScopeTruncated: t('启用规则范围已截断'),
}))
function reasons(point: PointStatus) {
  return point.reasons.map((reason) => reasonLabels.value[reason] ?? reason).join('；')
}
const overview = computed(() => {
  const assessment = selected.value?.assessment
  if (!assessment) return selected.value?.result ? t('调查结果已生成，请结合证据核查。') : ''
  return (
    {
      Present: t('已发现超阈值证据，原因仍需核查。'),
      NotFound: t('本次检查范围内未发现超阈值证据。'),
      Insufficient: t('当前证据不足，暂不能判断设备是否异常。'),
    }[assessment.anomalyEvidence] ?? t('请结合取证范围核查。')
  )
})
const usageNote = computed(() => {
  const record = selected.value?.runRecord
  const usage = record?.usage
  if (!usage) return t('旧记录缺少用量来源，实际消耗未知。')
  if (usage.source === 'simulated') return t('模拟运行，没有真实模型用量。')
  const prefix =
    (record?.leaseAttempt ?? 1) > 1 ? t('恢复执行：以下仅含本次执行，之前用量另存。') : ''
  if (usage.complete)
    return t('{0}模型服务报告：输入 {1}、输出 {2} tokens。', [
      prefix,
      usage.actualInputTokens,
      usage.actualOutputTokens,
    ])
  return t('{0}实际总用量未知；已报告输入 {1}、输出 {2} tokens，另有 {3} 次预留未确认。', [
    prefix,
    usage.reportedInputTokens,
    usage.reportedOutputTokens,
    usage.unknownAttempts,
  ])
})
const active = computed(
  () => selected.value && ['Pending', 'Running'].includes(selected.value.status),
)
const canCancel = computed(
  () =>
    active.value &&
    (selected.value?.triggerMode !== 'Proactive' ||
      (session.user?.roles.some((role) => ['Admin', 'MaintenanceEngineer'].includes(role)) ??
        false)),
)
const hasActiveRun = computed(() =>
  runs.value.some((run) => run.status === 'Pending' || run.status === 'Running'),
)
const canStart = computed(
  () =>
    !!capabilities.value &&
    !loadingRuns.value &&
    !error.value &&
    !hasActiveRun.value &&
    !busy.value &&
    !proposalBusy.value &&
    !proposalDirty.value,
)
const labels = computed<Record<string, string>>(() => ({
  Pending: t('等待调查'),
  Running: t('调查进行中'),
  Succeeded: t('调查完成'),
  Failed: t('调查失败'),
  Cancelled: t('已取消'),
  Invalidated: t('调查结果已失效'),
}))
const adviceLabels = computed(() => ({
  Ready: t('建议已可用'),
  NeedsMoreEvidence: t('需要补充关键证据'),
  NeedsExpertReview: t('需要专家复核'),
}))
const workOrderLabels = computed(() => ({
  DraftReady: t('可形成工单草稿'),
  NeedsInformation: t('缺少工单起草条件'),
  NotRecommended: t('暂不建议建单'),
}))
const priorities = computed<Record<string, string>>(() => ({
  Low: t('低'),
  Medium: t('中'),
  High: t('高'),
}))
const failures = computed<Record<string, string>>(() => ({
  Unavailable: t('模型服务暂时不可用，请稍后重试。'),
  Timeout: t('调查超时，未生成可靠结果。'),
  BudgetExceeded: t('本次调查已达到调用或内容上限，请查阅已有证据。'),
  Truncated: t('模型响应达到输出上限且内容不完整，未展示结论，请查阅已有证据。'),
  InvalidResponse: t('模型输出未通过事实或引用校验，未展示该答案。'),
  InvalidRequest: t('模型提出了不允许的工具调用，调查已停止。'),
  AuthorizationChanged: t('调查期间读取权限或资料已变化，请重新核查。'),
  InvalidConfiguration: t('调查服务与模型配置不一致，请联系管理员。'),
  NotConfigured: t('尚未配置模型连接，请联系管理员。'),
  LeaseExpired: t('调查执行中断且无法恢复，请重新开始。'),
}))
let generation = 0,
  disposed = false,
  reading = false,
  evidenceGeneration = 0
async function refresh() {
  if (busy.value || disposed || reading) return
  reading = true
  const current = ++generation
  try {
    const items = await request<Run[]>(`/alarms/${props.alarmId}/investigations`)
    if (disposed || current !== generation) return
    runs.value = items
    if (!items.some((run) => run.id === selectedId.value)) {
      choose()
      selectedId.value = items[0]?.id ?? ''
    }
    // Hide old excerpts when polling reports invalidation; expansion authorizes each fresh read.
    if (selected.value?.status === 'Invalidated') {
      evidenceGeneration++
      expanded.value = null
    }
    error.value = ''
  } catch (e) {
    if (disposed || current !== generation) return
    // Keep the proposal mounted during a transport or server failure; clear it on access errors.
    const transient = e instanceof ApiError && (e.status === 0 || e.status >= 500)
    if (!transient || (!proposalBusy.value && !proposalDirty.value)) runs.value = []
    evidenceGeneration++
    expanded.value = null
    error.value = () => (e instanceof Error ? e.message : t('调查记录暂不可读。'))
  } finally {
    reading = false
    if (current === generation) loadingRuns.value = false
  }
}
async function start() {
  if (!canStart.value) return
  busy.value = true
  actionError.value = ''
  choose()
  generation++
  try {
    const run = await request<Run>(
      `/alarms/${props.alarmId}/investigations?language=${locale.value}`,
      'POST',
    )
    if (disposed) return
    runs.value = [run, ...runs.value.filter((item) => item.id !== run.id)]
    selectedId.value = run.id
  } catch (e) {
    actionError.value = () => (e instanceof Error ? e.message : t('无法开始调查。'))
  } finally {
    busy.value = false
  }
}
async function cancel() {
  const run = selected.value
  if (!run || busy.value) return
  busy.value = true
  actionError.value = ''
  generation++
  try {
    const stopped = await request<Run>(`/investigations/${run.id}/cancel`, 'POST')
    if (!disposed) runs.value = runs.value.map((item) => (item.id === stopped.id ? stopped : item))
  } catch (e) {
    actionError.value = () => (e instanceof Error ? e.message : t('取消失败，请刷新状态。'))
  } finally {
    busy.value = false
  }
}
async function expand(id: string) {
  const runId = selected.value?.id
  if (!runId) return
  const current = ++evidenceGeneration
  expanded.value = null
  evidenceError.value = ''
  downloadError.value = ''
  try {
    const item = await request<Evidence>(
      `/investigations/${runId}/evidence/${encodeURIComponent(id)}`,
    )
    if (!disposed && current === evidenceGeneration && selected.value?.id === runId)
      expanded.value = item
  } catch (e) {
    if (disposed || current !== evidenceGeneration || selected.value?.id !== runId) return
    evidenceError.value = () => (e instanceof Error ? e.message : t('证据不可读，请重新调查。'))
    void refresh()
  }
}
async function downloadExpandedDocument(item: Evidence) {
  const loc = item.documentLocation
  if (!loc || downloadingEvidence.value) return
  downloadingEvidence.value = true
  downloadError.value = ''
  try {
    const apiPath = loc.downloadPath.replace(/^\/api\/v1/, '')
    const baseName = item.title.split(' · ')[0]?.trim() || 'document'
    const fallbackName = loc.parserVersion.startsWith('pdf')
      ? `${baseName}-v${loc.versionNumber}.pdf`
      : `${baseName}-v${loc.versionNumber}`
    await downloadDocument(apiPath, fallbackName)
  } catch (e) {
    downloadError.value = () => (e instanceof Error ? e.message : t('下载失败。'))
  } finally {
    downloadingEvidence.value = false
  }
}
function choose() {
  evidenceGeneration++
  expanded.value = null
  evidenceError.value = ''
  downloadError.value = ''
}
async function loadCapabilities() {
  capabilitiesError.value = ''
  try {
    capabilities.value = await request('/investigation-capabilities')
  } catch (e) {
    capabilitiesError.value = () => (e instanceof Error ? e.message : t('调查服务暂不可用。'))
  }
}
onMounted(() => {
  void loadCapabilities()
  void refresh()
})
const timer = setInterval(() => void refresh(), 3000)
const clockTimer = setInterval(() => {
  now.value = Date.now()
}, 1000)
onUnmounted(() => {
  disposed = true
  generation++
  clearInterval(timer)
  clearInterval(clockTimer)
})
</script>

<template>
  <section class="investigation-panel" :aria-label="t('告警只读调查')">
    <div class="section-title">
      <div>
        <h3>{{ t('AI 调查') }}</h3>
      </div>
      <div class="actions">
        <el-button :disabled="!canStart" @click="start" type="primary">
          {{ hasActiveRun ? t('正在调查…') : t('开始只读调查') }}
        </el-button>
        <el-button v-if="canCancel" :disabled="busy" @click="cancel">{{ t('取消调查') }}</el-button>
      </div>
    </div>
    <p v-if="capabilities?.externalData" class="path-note">
      {{
        t('外部模型：{0}。将发送本设备必要的告警、趋势、维护摘要和授权资料节选。', [
          capabilities.model,
        ])
      }}
    </p>
    <el-alert
      v-if="error || actionError"
      :title="error || actionError"
      type="error"
      :closable="false"
      show-icon
    />
    <div v-if="error" class="actions history-retry">
      <el-button :disabled="busy" @click="refresh">{{ t('重试读取调查记录') }}</el-button>
      <span v-if="selected" class="path-note">{{
        t('调查记录暂不可读，保留上次读取的内容和当前提案操作。')
      }}</span>
    </div>
    <div v-if="capabilitiesError" class="actions">
      <p role="alert" class="error-banner">{{ capabilitiesError }}</p>
      <el-button @click="loadCapabilities">{{ t('重试') }}</el-button>
    </div>
    <p v-else-if="!capabilities" class="path-note" role="status">
      {{ t('正在读取调查服务配置。') }}
    </p>
    <p v-if="loadingRuns" class="path-note" role="status">{{ t('正在读取调查记录。') }}</p>
    <p v-else-if="!selected && !error" class="path-note">
      {{ t('尚无调查记录。开始后可在此查看进度与引用。') }}
    </p>
    <template v-if="selected">
      <p class="investigation-status" role="status">
        <strong>{{ labels[selected.status] ?? selected.status }}</strong>
        <el-tag v-if="selected.triggerMode === 'Proactive'" type="info" size="small">{{
          t('系统主动调查')
        }}</el-tag>
        <span
          >{{
            selected.simulated
              ? t('模拟结果 · 不代表真实模型诊断')
              : t('模型 {0}', [selected.model])
          }}
          ·
          <time :datetime="selected.createdAt" :title="selected.createdAt">{{
            at(selected.createdAt, 'seconds')
          }}</time>
          {{ t('的调查快照') }}
          <template v-if="selected.id !== runs[0]?.id"> · {{ t('历史调查') }}</template></span
        >
      </p>
      <p v-if="selected.triggerMode === 'Proactive'" class="path-note">
        {{
          t(
            '由系统在授权范围内自动发起的只读调查；工单草稿与业务变更仍由具备维护权限的工程师核对并确认执行。',
          )
        }}
      </p>
      <p v-if="active" class="path-note">
        {{ t('已等待') }} {{ elapsed }} {{ t('秒 · 已获取') }} {{ selected.evidence.length }}
        {{ t('项证据。') }}
        {{
          selected.status === 'Pending'
            ? t('任务正在排队。')
            : selected.evidence.length
              ? t('正在等待模型完成分析与结果校验，完成后显示答案。')
              : t('正在收集授权证据。')
        }}
        {{ t('等待期间可查看已获取的证据，也可取消调查。') }}
      </p>
      <p
        v-if="selected.failureCode && selected.status === 'Failed'"
        class="error-banner"
        role="alert"
      >
        {{ failures[selected.failureCode] ?? t('调查未完成，请核查已有证据后重试。') }}
      </p>
      <article v-if="overview" class="investigation-overview" :aria-label="t('调查概览')">
        <h4>{{ t('调查评估') }} · {{ overview }}</h4>
        <div class="assessment-tags">
          <el-tag v-if="advice" :type="advice.status === 'Ready' ? 'info' : 'warning'">{{
            adviceLabels[advice.status] ?? advice.status
          }}</el-tag>
          <el-tag
            v-if="selected.assessment"
            :type="selected.assessment.dataTrust === 'Trusted' ? 'success' : 'warning'"
          >
            {{ t('数据：{0}', [trustLabels[selected.assessment.dataTrust] ?? t('不可验证')]) }}
          </el-tag>
        </div>
        <p v-if="observedAlarmPoint?.observation" class="snapshot-fact">
          <strong>{{
            observedAlarmPoint.currentTrust === 'Trusted'
              ? t('调查时告警测点读数')
              : t('告警测点留存读数（当前不可验证）')
          }}</strong>
          {{ observedAlarmPoint.code }} · {{ observedAlarmPoint.observation.value }}
          {{ observedAlarmPoint.unit }} · {{ observedAlarmPoint.observation.quality }} ·
          {{ t('有效时间') }} {{ at(observedAlarmPoint.observation.effectiveAt) }}
        </p>
        <p v-if="advice && alarmEventTrend?.derivedTrend?.change" class="snapshot-fact">
          <strong>{{ t('告警测点历史观测段') }}</strong>
          {{ at(alarmEventTrend.derivedTrend.change.from) }} —
          {{ at(alarmEventTrend.derivedTrend.change.to) }}
          <el-button link type="primary" @click="expand(alarmEventTrend.id)">
            {{ t('查看证据 {0}', [alarmEventTrend.id]) }}
          </el-button>
        </p>
        <p v-if="selected.assessment" class="path-note">
          {{ t('这是取证快照，不代表此刻状态，也不确认根因或设备安全。') }}
        </p>
        <p v-else class="path-note">
          {{ t('旧调查未记录双维度判断，请核对下方原始事实与限制。') }}
        </p>
        <div v-if="advice" class="advice-summary">
          <p v-if="advice.recommendations.length" class="next-recommendation">
            <strong>{{ t('建议下一步') }}</strong>
            <el-button
              v-if="nextRecommendation"
              link
              type="primary"
              @click="focusRecommendation(nextRecommendation.id)"
            >
              {{ taskKinds[nextRecommendation.kind] ?? nextRecommendation.kind }}
            </el-button>
            <el-button v-else link type="primary" @click="focusTaskList">{{
              t('查看核查任务')
            }}</el-button>
          </p>
          <details>
            <summary>{{ t('完整调查摘要') }}</summary>
            <p>{{ formatEvidenceText(advice.summary) }}</p>
            <p class="path-note">{{ formatEvidenceText(advice.statusReason) }}</p>
            <p v-if="advice.blockingGapIds.length" class="path-note">
              {{ t('关键缺项：') }}{{ advice.blockingGapIds.join('、') }}
            </p>
          </details>
        </div>
        <p v-else-if="legacyResult?.summary">{{ evidenceText(legacyResult.summary) }}</p>
      </article>
      <div class="investigation-workspace" :class="{ 'with-tasks': advice }">
        <ActionProposalPanel
          v-if="['Succeeded', 'Invalidated'].includes(selected.status)"
          :key="selected.id"
          ref="proposalPanel"
          :run-id="selected.id"
          :asset-id="selected.assetId"
          :available="selected.status === 'Succeeded'"
          :can-create-work-order="!advice || advice.workOrder.status === 'DraftReady'"
          @evidence="expand"
        >
          <div v-if="advice" class="work-order-suggestion">
            <el-tag :type="advice.workOrder.status === 'NeedsInformation' ? 'warning' : 'info'">
              {{ workOrderLabels[advice.workOrder.status] ?? advice.workOrder.status }}
            </el-tag>
            <p v-if="!advice.workOrder.draft">{{ advice.workOrder.reason }}</p>
            <p v-if="advice.workOrder.blockingGapIds.length" class="path-note">
              {{ t('关键缺项：') }}{{ advice.workOrder.blockingGapIds.join('、') }}
            </p>
            <template v-if="advice.workOrder.draft">
              <p>
                <strong>{{ advice.workOrder.draft.title }}</strong> ·
                {{
                  t('优先级 {0}', [
                    priorities[advice.workOrder.draft.priority] ?? advice.workOrder.draft.priority,
                  ])
                }}
              </p>
              <p class="work-order-purpose">{{ advice.workOrder.draft.objective }}</p>
              <p class="path-note">
                {{ t('核查任务数 {0}', [advice.workOrder.draft.recommendationIds.length]) }}
              </p>
              <details>
                <summary>{{ t('查看工单建议详情') }}</summary>
                <p>{{ advice.workOrder.reason }}</p>
                <p>{{ t('优先级依据') }} · {{ advice.workOrder.draft.priorityReason }}</p>
              </details>
            </template>
          </div>
        </ActionProposalPanel>
        <InvestigationAdvicePanel
          v-if="advice"
          :key="selected.id + ':advice'"
          :advice="advice"
          :subjects="subjects"
          :task-kinds="taskKinds"
          :task-list-id="taskListId"
          :recommendation-prefix="recommendationPrefix"
          @evidence="expand"
          @recommendation="focusRecommendation"
        />
      </div>
      <details v-if="legacyResult?.analysis?.length" class="investigation-disclosure">
        <summary>{{ t('趋势分析') }}</summary>
        <div
          v-for="(item, index) in legacyResult.analysis"
          :key="index"
          class="investigation-statement"
        >
          <p>{{ evidenceText(item.text) }}</p>
          <el-button
            v-for="id in item.evidenceIds"
            :key="id"
            link
            type="primary"
            class="citation"
            @click="expand(id)"
          >
            {{ t('查看依据') }} {{ id }}
          </el-button>
        </div>
      </details>
      <article v-if="legacyResult" class="investigation-next" :aria-label="t('下一步核查')">
        <h4>{{ t('下一步核查') }}</h4>
        <p v-if="!legacyResult.nextChecks.length" class="path-note">
          {{ t('暂无有依据的核查建议，请先查看证据与缺项。') }}
        </p>
        <ol class="next-checks">
          <li v-for="(item, index) in legacyResult.nextChecks" :key="index">
            <p>{{ evidenceText(item.text) }}</p>
            <details class="check-details">
              <summary>{{ t('查看依据与执行条件') }}</summary>
              <p v-if="item.record">{{ t('需记录：') }}{{ evidenceText(item.record) }}</p>
              <p v-if="item.completion">{{ t('完成条件：') }}{{ evidenceText(item.completion) }}</p>
              <p v-if="item.escalation">{{ t('升级条件：') }}{{ evidenceText(item.escalation) }}</p>
              <el-button
                v-for="id in item.evidenceIds"
                :key="id"
                link
                type="primary"
                class="citation"
                @click="expand(id)"
                >{{ t('查看依据') }} {{ id }}</el-button
              >
            </details>
          </li>
        </ol>
      </article>
      <details class="investigation-disclosure" :key="selected.id + ':evidence'">
        <summary>
          {{ t('事实、依据与限制') }}
          <span class="disclosure-count">
            {{ selected.evidence.length }} {{ t('项证据') }}
            <template v-if="selected.warnings.length">
              · {{ t('{0} 项数据与范围提示', [selected.warnings.length]) }}
            </template>
          </span>
        </summary>
        <section
          v-if="evidenceGroups.length"
          class="evidence-directory"
          :aria-label="t('证据目录')"
        >
          <h4>{{ t('证据目录') }}</h4>
          <div class="evidence-groups">
            <section v-for="group in evidenceGroups" :key="group.label">
              <h5>{{ group.label }} · {{ group.items.length }}</h5>
              <ul>
                <li v-for="item in group.items" :key="item.id">
                  <button type="button" class="evidence-link" @click="expand(item.id)">
                    <template v-if="item.kind === 'EventReadings'">{{ t('告警事件') }} · </template>
                    <template v-else-if="item.kind === 'RecoveryReadings'"
                      >{{ t('恢复阶段') }} ·
                    </template>
                    {{ formatEvidenceTitle(item) }}
                  </button>
                </li>
              </ul>
            </section>
          </div>
        </section>
        <article v-if="selected.assessment" :aria-label="t('数据可信度与异常证据')">
          <h4>{{ t('测点与时间窗口') }}</h4>
          <p class="path-note">
            {{ t('异常证据：') }}
            {{ anomalyLabels[selected.assessment.anomalyEvidence] ?? t('证据不足') }}
          </p>
          <p class="path-note">
            {{ t('截至') }}
            {{ at(selected.assessment.asOf) }}
            {{ t('的取证快照，不代表页面此刻状态。仅限下列测点与启用阈值；未检查启用测点') }}
            {{ selected.assessment.uninspectedPointCount }}
            {{ t('个。历史窗口单列；这些判断不确认根因、持续超限或设备安全。') }}
            {{ t('已检查测点数 {0}。', [selected.assessment.points.length]) }}
            <template v-if="selected.assessment.dataTrust !== 'Trusted'">
              {{ t('部分测点或覆盖范围尚未核实。') }}
            </template>
          </p>
          <div
            v-for="(point, index) in selected.assessment.points"
            :key="point.pointId"
            class="investigation-statement"
          >
            <p>
              <strong>{{ point.code }}</strong
              >：{{ trustLabels[point.currentTrust] ?? t('不可验证') }}{{ t('／异常判断：')
              }}{{ anomalyLabels[point.currentAnomaly] ?? t('证据不足') }}{{ t('；观测') }}
              {{ point.observation?.value ?? t('无值') }} {{ point.unit }}{{ t('，质量') }}
              {{ point.observation?.quality ?? t('未知') }}。
            </p>
            <p class="path-note">
              {{ reasons(point) }}{{ t('。来源') }} {{ point.sourceKind ?? t('未知')
              }}{{ t('；来源健康') }} {{ point.health?.state ?? t('未知')
              }}{{
                point.health && !point.health.isCurrent ? t('（记录已过期或版本不一致）') : ''
              }}。
            </p>
            <p v-if="point.observation" class="path-note">
              {{ t('有效时间') }} {{ at(point.observation.effectiveAt) }}{{ t('；接收时间') }}
              {{ at(point.observation.receivedAt) }}{{ t('；时间来源') }}
              {{ point.observation.timestampOrigin }}。
            </p>
            <details v-if="point.windows.length">
              <summary>{{ t('历史及完成分钟窗口的质量与覆盖') }}</summary>
              <p class="path-note">
                {{
                  t(
                    '分钟投影未保留逐样本的完整来源版本，因此有值窗口仍仅为部分核实，不能据此认定连续趋势。',
                  )
                }}
              </p>
              <p v-for="window in point.windows" :key="window.kind" class="path-note">
                {{ at(window.from) }} {{ t('至') }} {{ at(window.to)
                }}{{ t('（含起始、不含结束）：') }}{{ trustLabels[window.trust] ?? t('不可验证')
                }}{{ t('；可信') }} {{ window.goodCount }}，Bad {{ window.badCount }}，Uncertain
                {{ window.uncertainCount }}；{{ window.hasGap ? t('存在缺口') : t('未记录缺口')
                }}{{ t('；查询时间') }} {{ at(window.retrievedAt)
                }}{{ t('。仅代表已入库完成分钟。') }}
              </p>
            </details>
            <el-button
              v-if="selected.assessment.evidenceIds[index]"
              type="primary"
              class="secondary citation"
              @click="expand(selected.assessment.evidenceIds[index]!)"
              >{{ t('查看测点依据') }} {{ selected.assessment.evidenceIds[index] }}</el-button
            >
          </div>
        </article>
        <div v-if="legacyResult" class="investigation-columns">
          <article>
            <h4>{{ t('有据可查的事实') }}</h4>
            <p v-if="!legacyResult.observations.length">{{ t('本次未生成事实结论。') }}</p>
            <div
              v-for="(item, index) in legacyResult.observations"
              :key="index"
              class="investigation-statement"
            >
              <p>{{ evidenceText(item.text) }}</p>
              <el-button
                v-for="id in item.evidenceIds"
                :key="id"
                class="secondary citation"
                @click="expand(id)"
                type="primary"
              >
                {{ t('查看证据') }} {{ id }}
              </el-button>
            </div>
          </article>
          <article v-if="legacyResult.hypotheses.length">
            <h4>{{ t('待验证假设') }}</h4>
            <div
              v-for="(item, index) in legacyResult.hypotheses"
              :key="index"
              class="investigation-statement"
            >
              <p>{{ evidenceText(item.text) }}</p>
              <p v-if="item.basis">{{ t('支持依据：') }}{{ evidenceText(item.basis) }}</p>
              <p v-if="item.limitations">
                {{ t('证据不足：') }}{{ evidenceText(item.limitations) }}
              </p>
              <small
                >{{ t('证据支持：') }}{{ item.support === 'moderate' ? t('中等') : t('有限')
                }}{{ t('。核实方式：') }}{{ evidenceText(item.verification) }}</small
              >
              <div>
                <el-button
                  v-for="id in item.evidenceIds"
                  :key="id"
                  class="secondary citation"
                  @click="expand(id)"
                  type="primary"
                >
                  {{ t('查看依据') }} {{ id }}
                </el-button>
              </div>
            </div>
          </article>
          <article v-if="legacyResult.missingInformation.length">
            <h4>{{ t('仍缺少的信息') }}</h4>
            <ul>
              <li v-for="item in legacyResult.missingInformation" :key="item">
                {{ evidenceText(item) }}
              </li>
            </ul>
          </article>
        </div>
        <article v-if="selected.warnings.length">
          <h4>{{ t('数据与范围提示') }}</h4>
          <ul class="investigation-warnings">
            <li v-for="warning in selected.warnings" :key="warning">
              {{ formatEvidenceFact(warning, 'DataQuality') }}
            </li>
          </ul>
        </article>
      </details>
      <p v-if="evidenceError" class="error-banner" role="alert">{{ evidenceError }}</p>
      <SidePanel
        v-if="expanded"
        mode="dialog"
        :title="expanded.id + ' · ' + formatEvidenceTitle(expanded)"
        :subtitle="t('AI 调查 / 授权证据')"
        @close="expanded = null"
      >
        <aside class="investigation-evidence">
          <p class="path-note">
            {{ t('取数时间') }} {{ at(expanded.retrievedAt) }}
            {{ t('· 本次展开已重新检查读取权限') }}
          </p>
          <div v-if="expanded.documentLocation" class="actions document-citation-meta">
            <el-tag
              size="small"
              :type="expanded.documentLocation.isAssetSpecific ? 'success' : 'info'"
            >
              {{
                expanded.documentLocation.isAssetSpecific ? t('设备专用资料') : t('工厂通用资料')
              }}
            </el-tag>
            <span class="path-note">
              {{ t('版本') }} {{ expanded.documentLocation.versionNumber }}
              <template v-if="expanded.documentLocation.section">
                · {{ expanded.documentLocation.section }}</template
              >
              ·
              <template v-if="expanded.documentLocation.startPage != null">
                {{
                  expanded.documentLocation.endPage &&
                  expanded.documentLocation.endPage > expanded.documentLocation.startPage
                    ? t('页 {0}–{1}', [
                        expanded.documentLocation.startPage,
                        expanded.documentLocation.endPage,
                      ])
                    : t('页 {0}', [expanded.documentLocation.startPage])
                }}
              </template>
              <template v-else>
                {{
                  t('行 {0}–{1}', [
                    expanded.documentLocation.startLine,
                    expanded.documentLocation.endLine,
                  ])
                }}
              </template>
              · {{ expanded.documentLocation.parserVersion }}
            </span>
            <el-button
              size="small"
              type="primary"
              :disabled="downloadingEvidence"
              @click="downloadExpandedDocument(expanded)"
            >
              {{ t('下载原文件') }}
            </el-button>
          </div>
          <p v-if="downloadError" class="error-banner" role="alert">{{ downloadError }}</p>
          <p v-for="(fact, index) in expanded.facts" :key="index" class="evidence-text">
            {{ formatEvidenceFact(fact, expanded.kind) }}
          </p>
          <details v-if="expanded.derivedTrend" class="original-evidence">
            <summary>{{ t('核对计算样本') }} · {{ expanded.derivedTrend.samples.length }}</summary>
            <p>{{ t('算法版本') }}：{{ expanded.derivedTrend.algorithmVersion }}</p>
            <el-table :data="expanded.derivedTrend.samples" row-key="id" max-height="320">
              <el-table-column prop="id" :label="t('样本标识')" min-width="280" />
              <el-table-column :label="t('有效时间')" min-width="180">
                <template #default="{ row }">{{ at(row.effectiveAt) }}</template>
              </el-table-column>
              <el-table-column prop="value" :label="t('观测值')" min-width="90" />
              <el-table-column prop="quality" :label="t('质量')" min-width="90" />
              <el-table-column prop="sourceVersion" :label="t('来源版本')" min-width="100" />
              <el-table-column prop="pointVersion" :label="t('测点版本')" min-width="100" />
              <el-table-column prop="mappingVersion" :label="t('映射版本')" min-width="100" />
            </el-table>
          </details>
          <details v-if="locale === 'en'" class="original-evidence">
            <summary>{{ t('查看原始证据') }}</summary>
            <h5>{{ expanded.title }}</h5>
            <p v-for="(fact, index) in expanded.facts" :key="index" class="evidence-text">
              {{ fact }}
            </p>
          </details>
          <details class="original-evidence">
            <summary>{{ t('证据来源标识') }}</summary>
            <dl class="evidence-provenance">
              <dt>{{ t('证据类型') }}</dt>
              <dd>{{ expanded.kind }}</dd>
              <template v-if="expanded.resourceId">
                <dt>{{ t('来源标识') }}</dt>
                <dd>{{ expanded.resourceId }}</dd>
              </template>
              <template v-if="expanded.versionId">
                <dt>{{ t('版本标识') }}</dt>
                <dd>{{ expanded.versionId }}</dd>
              </template>
              <template v-if="expanded.chunkId">
                <dt>{{ t('片段标识') }}</dt>
                <dd>{{ expanded.chunkId }}</dd>
              </template>
              <template v-if="expanded.sha256">
                <dt>SHA-256</dt>
                <dd>{{ expanded.sha256 }}</dd>
              </template>
            </dl>
          </details>
        </aside>
      </SidePanel>
    </template>
    <details class="investigation-disclosure">
      <summary>{{ t('调查运行记录') }}</summary>
      <el-form-item v-if="runs.length" :label="t('我的调查记录')"
        ><el-select
          filterable
          v-model="selectedId"
          :disabled="busy || proposalBusy || proposalDirty"
          @change="choose"
        >
          <el-option
            v-for="run in runs"
            :key="run.id"
            :value="run.id"
            :label="at(run.createdAt, 'seconds') + ' · ' + (labels[run.status] ?? run.status)"
          />
        </el-select>
      </el-form-item>
      <template v-if="selected">
        <p class="path-note">
          {{ t('调查提交时间') }} {{ at(selected.createdAt) }}
          <template v-if="selected.completedAt">
            · {{ t('调查完成时间') }} {{ at(selected.completedAt) }}</template
          >
        </p>
        <div v-if="selected.modelRounds != null" class="run-details">
          <h4>{{ t('调用与用量记录') }}</h4>
          <p class="path-note">
            {{ t('模型') }} {{ selected.modelRounds }} {{ t('轮，读取') }} {{ selected.toolCalls }}
            {{ t('次；预算核算输入') }} {{ selected.inputTokens }}{{ t('、输出') }}
            {{ selected.outputTokens }} {{ t('tokens（含未确认预留）。') }}{{ usageNote }}
          </p>
        </div>
      </template>
    </details>
    <details class="investigation-disclosure">
      <summary>{{ t('AI 调查设置') }}</summary>
      <p v-if="capabilities" class="path-note">
        {{ t('服务端已配置模型：{0}', [capabilities.model]) }}
        <RouterLink v-if="session.admin" class="settings-link" to="/settings">{{
          t('设置')
        }}</RouterLink>
      </p>
      <p class="path-note">
        {{ t('调查只读取资料；告警确认、维修与创建工单仍由人员操作。') }}
        <template v-if="capabilities && !capabilities.externalData">
          {{ t('当前使用模拟模型，不向外部发送业务资料。') }}
        </template>
      </p>
      <template v-if="selected">
        <p class="path-note">
          {{
            t('调查语言：{0}。事实可随界面切换语言，原文可在证据详情查看。', [
              selected.language === 'en' ? 'English' : '简体中文',
            ])
          }}
          <span v-if="(selected.language ?? 'zh-CN') !== locale">
            {{ t('如需用当前语言生成分析建议，请重新发起调查；事实与证据展示可直接切换语言。') }}
          </span>
        </p>
      </template>
    </details>
  </section>
</template>

<style scoped>
.investigation-panel {
  margin-top: 16px;
  padding-top: 16px;
  border-top: 1px solid var(--line);
}
.history-retry {
  margin-block: 8px;
}
.history-retry .path-note {
  margin: 0;
}
.investigation-panel .section-title h3 {
  margin: 0;
}
.investigation-panel .section-title {
  gap: 8px 12px;
  flex-wrap: wrap;
}
.advice-summary {
  margin-top: 8px;
  overflow-wrap: anywhere;
}
.advice-summary p {
  margin-block: 6px;
}
.snapshot-fact {
  margin: 8px 0 0;
}
.snapshot-fact strong,
.next-recommendation strong {
  margin-inline-end: 8px;
}
.advice-summary > details > summary {
  font-size: 13px;
  color: var(--green);
}
.investigation-workspace {
  display: grid;
  gap: 12px;
  align-items: start;
}
.investigation-workspace > * {
  min-width: 0;
}
@media (min-width: 1000px) {
  .investigation-workspace.with-tasks {
    grid-template-columns: minmax(0, 2fr) minmax(0, 3fr);
  }
}
.work-order-suggestion {
  overflow-wrap: anywhere;
}
.work-order-suggestion p {
  margin-block: 6px;
}
.investigation-status {
  display: flex;
  flex-wrap: wrap;
  gap: 4px 12px;
  margin-block: 8px;
  padding-block: 8px;
}
.investigation-status span {
  font-size: 13px;
  color: var(--muted);
}
.investigation-overview {
  padding: 0 0 12px;
}
.investigation-overview .path-note {
  margin-top: 6px;
}
.investigation-overview h4 {
  margin: 0 0 8px;
  font-size: 16px;
  line-height: 1.6;
}
.assessment-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}
.investigation-next {
  padding-block: 4px 12px;
}
.investigation-next h4 {
  margin: 8px 0;
}
.next-checks {
  margin: 0;
  padding-left: 24px;
}
.next-checks > li {
  padding: 4px 0 12px 4px;
}
.next-checks > li::marker {
  color: var(--muted);
  font-weight: 600;
}
.next-checks p {
  margin: 4px 0 8px;
  line-height: 1.7;
  overflow-wrap: anywhere;
}
.check-details {
  font-size: 13px;
  color: var(--el-text-color-regular);
}
.check-details summary {
  color: var(--el-color-primary);
}
.investigation-disclosure {
  margin-top: 10px;
  padding-block: 6px;
  border-top: 1px solid var(--line);
}
.investigation-disclosure > summary {
  font-weight: 600;
  line-height: 1.7;
}
.investigation-panel summary {
  cursor: pointer;
  padding-block: 4px;
}
.investigation-panel summary:focus-visible {
  outline: 2px solid var(--el-color-primary);
  outline-offset: 4px;
  border-radius: 2px;
}
.disclosure-count {
  margin-left: 8px;
  font-size: 12px;
  font-weight: 400;
  color: var(--muted);
}
.investigation-disclosure[open] > summary {
  margin-bottom: 12px;
}
.investigation-disclosure article + article {
  margin-top: 20px;
}
.investigation-warnings {
  padding-left: 20px;
  line-height: 1.7;
  font-size: 13px;
}
.investigation-warnings li + li {
  margin-top: 8px;
}
.investigation-columns {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 16px;
}
.investigation-columns article {
  min-width: 0;
}
.investigation-statement {
  padding-bottom: 12px;
  overflow-wrap: anywhere;
}
.citation {
  font-size: 13px;
  margin: 4px 8px 4px 0;
}
.run-details {
  margin-top: 8px;
}
.investigation-evidence {
  padding: 16px;
  overflow-wrap: anywhere;
}
.evidence-groups section + section {
  margin-top: 8px;
}
.evidence-groups h5 {
  margin: 8px 0 4px;
}
.evidence-groups ul {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(min(100%, 250px), 1fr));
  gap: 0 16px;
  margin: 0;
  padding: 0;
  list-style: none;
}
.evidence-link {
  padding: 4px 0;
  border: 0;
  background: transparent;
  color: var(--green);
  font: inherit;
  text-align: left;
  overflow-wrap: anywhere;
  cursor: pointer;
}
.evidence-link:hover {
  background: transparent;
  text-decoration: underline;
}
.settings-link {
  text-decoration: underline;
}
.evidence-provenance dd {
  margin: 0 0 6px;
  overflow-wrap: anywhere;
}
.evidence-text {
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}
.investigation-panel details .actions,
.document-citation-meta {
  flex-wrap: wrap;
}
.document-citation-meta {
  gap: 8px;
  align-items: center;
  margin-block: 8px;
}
@media (max-width: 760px) {
  .disclosure-count {
    display: block;
    margin-left: 18px;
  }
}
</style>
