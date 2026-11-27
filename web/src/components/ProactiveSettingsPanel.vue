<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { listAll, request, type DirectoryRecord } from '../api'
import { messageRef, t } from '../i18n'
import { formatDateTime as at } from '../time'

interface ProactivePolicy {
  plantId: string
  enabled: boolean
  allowedAssetIds: string[]
  allowedEventTypes: string[]
  cooldownSeconds: number
  candidateTtlSeconds: number
  dailyBudget: number
  maxConcurrentRuns: number
  language: 'zh-CN' | 'en'
  version: number
  dailyUsed: number
  dailyRemaining: number
  activeProactiveRuns: number
  globalKillSwitchActive: boolean
}

interface ProactiveCandidate {
  id: string
  assetCode: string
  pointCode: string
  eventType: string
  measurementChainState: string
  status: string
  decisionReason: string | null
  detectedAt: string
  duplicateDeliveryCount: number
  aiRunId: string | null
}

const plants = ref<DirectoryRecord[]>([])
const selectedPlantId = ref('')
const assets = ref<DirectoryRecord[]>([])
const policy = ref<ProactivePolicy>()
const candidates = ref<ProactiveCandidate[]>([])

const enabled = ref(false)
const allowedAssetIds = ref<string[]>([])
const dailyBudget = ref('5')
const maxConcurrentRuns = ref('1')
const cooldownSeconds = ref('300')
const candidateTtlSeconds = ref('900')
const language = ref<'zh-CN' | 'en'>('zh-CN')

const loading = ref(false)
const saving = ref(false)
const error = messageRef()
const saved = messageRef()

const statusLabels: Record<string, string> = {
  Pending: '待分派',
  SuppressedCooldown: '冷却抑制',
  ObservedOnly: '仅观测不建单',
  Expired: '已过期',
  Dispatched: '已发起调查',
  DeferredManual: '退回人工',
  SuppressedDuplicate: '重复抑制',
}

async function loadPlantData() {
  if (!selectedPlantId.value) return
  loading.value = true
  error.value = ''
  saved.value = ''
  try {
    const [assetList, loadedPolicy, candidateList] = await Promise.all([
      listAll(`/assets?plantId=${encodeURIComponent(selectedPlantId.value)}`),
      request<ProactivePolicy>(
        `/settings/proactive?plantId=${encodeURIComponent(selectedPlantId.value)}`,
      ),
      request<ProactiveCandidate[]>(
        `/proactive/candidates?plantId=${encodeURIComponent(selectedPlantId.value)}&limit=20`,
      ),
    ])
    assets.value = assetList.filter((item) => !item.isArchived)
    policy.value = loadedPolicy
    candidates.value = candidateList
    enabled.value = loadedPolicy.enabled
    allowedAssetIds.value = [...loadedPolicy.allowedAssetIds]
    dailyBudget.value = String(loadedPolicy.dailyBudget)
    maxConcurrentRuns.value = String(loadedPolicy.maxConcurrentRuns)
    cooldownSeconds.value = String(loadedPolicy.cooldownSeconds)
    candidateTtlSeconds.value = String(loadedPolicy.candidateTtlSeconds)
    language.value = loadedPolicy.language
  } catch (e) {
    error.value = () => (e instanceof Error ? e.message : t('主动调查策略读取失败。'))
  } finally {
    loading.value = false
  }
}

async function init() {
  loading.value = true
  error.value = ''
  try {
    const plantList = await listAll('/plants')
    plants.value = plantList.filter((item) => !item.isArchived)
    if (!selectedPlantId.value && plants.value.length > 0) {
      selectedPlantId.value = plants.value[0].id
    }
    if (selectedPlantId.value) {
      await loadPlantData()
    }
  } catch (e) {
    error.value = () => (e instanceof Error ? e.message : t('主动调查策略读取失败。'))
  } finally {
    loading.value = false
  }
}

async function save() {
  if (!policy.value || !selectedPlantId.value || saving.value) return
  saving.value = true
  error.value = ''
  saved.value = ''
  try {
    const updated = await request<ProactivePolicy>(
      `/settings/proactive?plantId=${encodeURIComponent(selectedPlantId.value)}`,
      'PUT',
      {
        enabled: enabled.value,
        allowedAssetIds: allowedAssetIds.value,
        allowedEventTypes: ['TrustedAlarmRaised'],
        cooldownSeconds: Number(cooldownSeconds.value),
        candidateTtlSeconds: Number(candidateTtlSeconds.value),
        dailyBudget: Number(dailyBudget.value),
        maxConcurrentRuns: Number(maxConcurrentRuns.value),
        language: language.value,
        version: policy.value.version,
      },
    )
    policy.value = updated
    enabled.value = updated.enabled
    allowedAssetIds.value = [...updated.allowedAssetIds]
    dailyBudget.value = String(updated.dailyBudget)
    maxConcurrentRuns.value = String(updated.maxConcurrentRuns)
    cooldownSeconds.value = String(updated.cooldownSeconds)
    candidateTtlSeconds.value = String(updated.candidateTtlSeconds)
    language.value = updated.language
    saved.value = () => t('主动调查策略已保存。')
  } catch (e) {
    error.value = () => (e instanceof Error ? e.message : t('主动调查策略保存失败，请刷新核对。'))
  } finally {
    saving.value = false
  }
}

onMounted(() => {
  void init()
})
</script>

<template>
  <section class="proactive-settings-card" aria-labelledby="proactive-settings-title">
    <h2 id="proactive-settings-title">{{ t('主动只读调查策略') }}</h2>
    <p class="muted">
      {{
        t(
          '默认关闭。仅当所选工厂、设备与可信阈值告警满足去重、冷却与每日预算闸门时，系统才以只读身份自动发起调查；建单、确认告警与设备写入仍必须由人工确认。',
        )
      }}
    </p>

    <el-alert v-if="error" :title="error" type="error" :closable="false" show-icon />
    <el-alert
      v-if="policy?.globalKillSwitchActive"
      :title="t('服务端已启用主动调查全局停用开关，当前不会自动发起任何新调查。')"
      type="warning"
      :closable="false"
      show-icon
    />

    <el-skeleton v-if="loading && !policy" :rows="4" animated />

    <template v-else-if="plants.length > 0">
      <el-form label-position="top" @submit.prevent="save">
        <el-form-item :label="t('目标工厂')">
          <el-select
            v-model="selectedPlantId"
            :disabled="loading || saving"
            @change="loadPlantData"
          >
            <el-option
              v-for="plant in plants"
              :key="plant.id"
              :value="plant.id"
              :label="`${plant.code} · ${plant.name}`"
            />
          </el-select>
        </el-form-item>

        <template v-if="policy">
          <div class="policy-summary">
            <el-tag :type="policy.enabled && !policy.globalKillSwitchActive ? 'success' : 'info'">
              {{ policy.enabled ? t('已启用') : t('未启用') }}
            </el-tag>
            <span class="muted">
              {{
                t('今日已用 {0}/{1} 次（剩余 {2} 次）· 当前运行中 {3} 个', [
                  policy.dailyUsed,
                  policy.dailyBudget,
                  policy.dailyRemaining,
                  policy.activeProactiveRuns,
                ])
              }}
            </span>
          </div>

          <el-form-item>
            <el-checkbox v-model="enabled" :disabled="saving" @change="saved = ''">
              {{ t('允许本工厂对选定设备的可信告警自动发起只读调查') }}
            </el-checkbox>
          </el-form-item>

          <el-form-item :label="t('允许自动调查的设备')">
            <el-select
              v-model="allowedAssetIds"
              multiple
              :disabled="saving"
              :placeholder="t('选择设备')"
              @change="saved = ''"
            >
              <el-option
                v-for="asset in assets"
                :key="asset.id"
                :value="asset.id"
                :label="`${asset.code} · ${asset.name}`"
              />
            </el-select>
          </el-form-item>

          <p class="muted">
            {{ t('触发事件类型范围：仅限可信阈值告警；坏值与断流仅记录测量链状态。') }}
          </p>

          <div class="proactive-grid">
            <el-form-item :label="t('每日自动调查预算（1–100）')">
              <el-input v-model="dailyBudget" type="number" :disabled="saving" />
            </el-form-item>
            <el-form-item :label="t('单厂并发上限（1–5）')">
              <el-input v-model="maxConcurrentRuns" type="number" :disabled="saving" />
            </el-form-item>
            <el-form-item :label="t('同测点规则冷却秒数（30–86400）')">
              <el-input v-model="cooldownSeconds" type="number" :disabled="saving" />
            </el-form-item>
            <el-form-item :label="t('候选事件有效期秒数（60–86400）')">
              <el-input v-model="candidateTtlSeconds" type="number" :disabled="saving" />
            </el-form-item>
            <el-form-item :label="t('自动调查语言')">
              <el-select v-model="language" :disabled="saving">
                <el-option value="zh-CN" :label="t('简体中文')" />
                <el-option value="en" label="English" />
              </el-select>
            </el-form-item>
          </div>

          <div class="proactive-actions">
            <el-button type="primary" native-type="submit" :loading="saving" :disabled="loading">
              {{ t('保存主动调查策略') }}
            </el-button>
            <el-button :disabled="saving || loading" @click="loadPlantData">
              {{ t('刷新策略与候选事件') }}
            </el-button>
          </div>
          <p v-if="saved" role="status">{{ saved }}</p>
        </template>
      </el-form>

      <div class="candidates-section">
        <h3>{{ t('近期主动候选事件') }}</h3>
        <p v-if="candidates.length === 0" class="muted">{{ t('当前工厂暂无候选事件记录。') }}</p>
        <el-table v-else :data="candidates" row-key="id" size="small">
          <el-table-column :label="t('设备')" prop="assetCode" width="110" />
          <el-table-column :label="t('测点')" prop="pointCode" width="140" />
          <el-table-column :label="t('事件类型')" prop="eventType" min-width="170" />
          <el-table-column :label="t('状态')" width="130">
            <template #default="{ row }">
              <el-tag size="small" type="info">{{
                t(statusLabels[row.status] ?? row.status)
              }}</el-tag>
            </template>
          </el-table-column>
          <el-table-column :label="t('判定原因')" prop="decisionReason" min-width="170" />
          <el-table-column :label="t('重复投递')" prop="duplicateDeliveryCount" width="90" />
          <el-table-column :label="t('检测时间')" min-width="180">
            <template #default="{ row }">
              {{ at(row.detectedAt, 'seconds') }}
            </template>
          </el-table-column>
        </el-table>
      </div>
    </template>
  </section>
</template>

<style scoped>
.proactive-settings-card {
  max-width: 960px;
  margin-top: 24px;
  padding: 28px;
  background: #fff;
  border: 1px solid #dce2e7;
  border-radius: 12px;
}
.policy-summary {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 12px;
  margin-bottom: 16px;
}
.proactive-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
  gap: 12px;
}
.proactive-actions {
  display: flex;
  gap: 12px;
  margin-top: 16px;
}
.candidates-section {
  margin-top: 24px;
}
.muted {
  color: #526171;
  line-height: 1.7;
}
</style>
