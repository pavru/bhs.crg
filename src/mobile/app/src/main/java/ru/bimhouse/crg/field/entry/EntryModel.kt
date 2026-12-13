package ru.bimhouse.crg.field.entry

import android.app.Application
import android.net.Uri
import android.provider.OpenableColumns
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.JsonObject
import ru.bimhouse.crg.field.join.FieldBinding
import ru.bimhouse.crg.field.parseFieldInstant
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.util.UUID

internal enum class EntryPage { REPORTS, ASSIGNMENTS, NON_PROJECT, CONNECTION, PROFILE }
internal class EntryModel(application: Application) : AndroidViewModel(application) {
    var session by mutableStateOf<FieldSession?>(null)
        private set
    var loading by mutableStateOf(true)
        private set
    var reports by mutableStateOf(emptyList<LocalReport>())
        private set
    var pendingIds by mutableStateOf(emptySet<String>())
        private set
    var selected by mutableStateOf<String?>(null)
        private set
    var showReport by mutableStateOf(false)
        private set
    var page by mutableStateOf(EntryPage.REPORTS)
        private set
    var editor by mutableStateOf<LineEditor?>(null)
        private set
    var creating by mutableStateOf(false)
        private set
    var message by mutableStateOf<String?>(null)
        private set
    var saving by mutableStateOf(false)
        private set
    var hoursText by mutableStateOf("")
        private set
    var exchange by mutableStateOf<FieldExchangeState?>(null)
        private set
    var deliveries by mutableStateOf(emptyMap<String, FieldDeliveryState>())
        private set
    var reminderTime by mutableStateOf<java.time.LocalTime?>(null)
        private set
    var managerReport by mutableStateOf<LocalReport?>(null)
        private set
    var catalogMappingId by mutableStateOf<String?>(null)
        private set
    var photoLimits by mutableStateOf<FieldPhotoLimits?>(null)
        private set
    var photoQueue by mutableStateOf(emptyList<QueuedPhoto>())
        private set
    val assignments = AssignmentEntryState()
    var nonProjectAssignments by mutableStateOf(emptyMap<String, NonProjectAssignmentSnapshot>())
        private set
    var nonProjectDrafts by mutableStateOf(emptyMap<String, NonProjectDraft>())
        private set
    val assignmentsVisible: Boolean get() = assignments.visible(activeDeviceId, exchange)

    private var store: OfflineReportStore? = null
    private var realBinding = false
    private var activeDeviceId by mutableStateOf<String?>(null)
    private var officeNetworkOnly = false
    private var exchangeObserver: Job? = null
    private val writes = Mutex()
    val acceptedRepair = AcceptedRepair()

    val current: LocalReport? get() = reports.find { it.report.id == selected }
    fun night(now: Instant): LocalReport? = reports.firstOrNull {
        val report = it.report
        val today = now.atZone(ZoneId.of(report.siteZoneId ?: report.companyZoneId)).toLocalDate()
        !report.isNonProject && report.shift == Shift.NIGHT && report.date == today.minusDays(1).toString() &&
            report.status.keyEditable && now < parseFieldInstant(report.windowEndsAt)
    }

    init {
        viewModelScope.launch {
            try {
                writes.withLock {
                    if (!realBinding) changeProfile(EntryBootstrap.load(application))
                }
            } catch (error: CancellationException) {
                throw error
            } catch (_: Exception) {
                message = "Не удалось открыть данные на телефоне."
            } finally {
                loading = false
            }
        }
    }

    suspend fun applyBinding(binding: FieldBinding?) {
        writes.withLock {
            if (binding == null && !realBinding) return
            realBinding = binding != null
            val deviceChanged = activeDeviceId != binding?.credentials?.deviceId
            activeDeviceId = binding?.credentials?.deviceId
            officeNetworkOnly = binding?.usesOfficeNetwork == true
            val profile = binding?.let {
                FieldSession(
                    checkNotNull(it.reportOwner), it.organizationName, "",
                    ZoneId.of(checkNotNull(it.companyZoneId)), emptyList(), emptyList(), emptyList(),
                )
            }
            if (profile != null && profile.owner == session?.owner && profile.productName == session?.productName &&
                exchangeObserver != null
            ) {
                if (deviceChanged) exchangeSchedule().request(profile.owner, afterLocalWrite = true)
                return
            }
            val oldOwner = session?.owner
            try {
                changeProfile(profile)
                if (oldOwner != null && oldOwner != profile?.owner) {
                    reminders().stop(oldOwner)
                    exchangeSchedule().stop(oldOwner)
                }
                if (profile != null) {
                    exchangeSchedule().start(profile.owner)
                    reminderTime = reminders().time(profile.owner)
                    reminders().restore(profile)
                    observeExchange()
                }
                message = null
            } catch (error: CancellationException) {
                throw error
            } catch (_: Exception) {
                changeProfile(null)
                message = "Не удалось открыть отчёты этой компании на телефоне."
            }
        }
    }

    private suspend fun changeProfile(profile: FieldSession?) {
        exchangeObserver?.cancel()
        exchangeObserver = null
        val opened = profile?.let { OfflineReportStore.open(getApplication(), it.owner) }
        val saved: List<LocalReport>
        val queue: Set<String>
        val savedPhotos: List<QueuedPhoto>
        val savedLimits: FieldPhotoLimits?
        val closed: Set<String>
        val savedDeliveries: Map<String, FieldDeliveryState>
        val unsaved: Map<String, NonProjectDraft>
        try {
            saved = opened?.reports().orEmpty()
            queue = opened?.pendingActions()?.mapTo(mutableSetOf()) { it.reportId }.orEmpty()
            savedPhotos = opened?.photoQueue().orEmpty()
            savedLimits = opened?.photoLimits()
            closed = opened?.knownClosedReports().orEmpty()
            savedDeliveries = opened?.deliveryStates()?.associateBy { it.reportId }.orEmpty()
            unsaved = opened?.nonProjectDrafts()?.associateBy { it.key }.orEmpty()
        } catch (error: Exception) {
            opened?.close()
            throw error
        }
        store?.close()
        store = opened
        nonProjectAssignments = opened?.nonProjectSnapshots().orEmpty()
        nonProjectDrafts = unsaved
        reports = saved
        pendingIds = queue
        photoQueue = savedPhotos
        photoLimits = savedLimits
        selected = saved.firstOrNull()?.report?.id
        hoursText = saved.firstOrNull()?.report?.hours.orEmpty()
        showReport = false
        page = EntryPage.REPORTS
        editor = null
        creating = false
        session = profile
        exchange = null
        deliveries = savedDeliveries
        acceptedRepair.reset()
        acceptedRepair.closedIds = closed
        assignments.scope = ASSIGNMENT_TODAY
        assignments.choice = null
        assignments.fromAssignment = false
        assignments.refresh(opened)
        reminderTime = null
        managerReport = null
        catalogMappingId = null
    }

    private fun exchangeSchedule() = FieldExchangeSchedule(getApplication(), officeNetworkOnly)

    fun requestExchange() {
        if (realBinding) session?.let { exchangeSchedule().request(it.owner) }
    }

    private fun reminders() = FieldReminder(getApplication())

    fun changeReminder(time: java.time.LocalTime?) {
        if (!realBinding) return
        val profile = session ?: return
        reminders().change(profile, time)
        reminderTime = time
    }

    fun viewManagerReport(localId: String) {
        val id = deliveries[localId]?.managerId() ?: return
        val openStore = store ?: return
        val profile = session ?: return
        viewModelScope.launch {
            val remote = openStore.remoteReport(id)?.toLocalReport(profile, null, emptyMap())
            if (store !== openStore) return@launch
            if (remote == null) {
                message = "Обновите связь, чтобы открыть отчёт менеджера."
                requestExchange()
            } else managerReport = remote
        }
    }

    fun closeManagerReport() { managerReport = null }

    fun sendManagerEdit(localId: String) {
        val state = deliveries[localId] ?: return
        val managerId = state.managerId() ?: return
        runWrite(scheduleExchange = true) { confirmManagerEdit(localId, managerId) }
    }

    fun mapWork(localId: String, lineId: String, workId: String, variantId: String?) {
        val kind = session?.work(workId) ?: return
        runWrite { mapCatalogLine(localId, lineId) { it.chooseCatalogWork(kind, variantId) } }
    }

    fun mapMaterial(localId: String, lineId: String, index: Int, materialId: String) {
        val choice = session?.materials?.find { it.id == materialId } ?: return
        runWrite { mapCatalogLine(localId, lineId) { it.chooseCatalogMaterial(index, choice) } }
    }

    fun beginCatalogMapping(id: String) { catalogMappingId = id }
    fun closeCatalogMapping() { catalogMappingId = null }

    fun submitCatalogMapping(id: String) {
        val local = reports.find { it.report.id == id } ?: return
        if (local.lines.any(WorkLine::needsCatalogMapping)) return
        closeCatalogMapping()
        open(id)
        if (local.report.status.keyEditable) submit() else requestExchange()
    }

    private suspend fun OfflineReportStore.mapCatalogLine(localId: String, lineId: String, map: (WorkLine) -> WorkLine) {
        val local = requireNotNull(report(UUID.fromString(localId)))
        check(local.report.constructionId != null) { "Сопоставление доступно для известной стройки." }
        if (mapQueuedRepairCatalogLine(localId, lineId, map)) return
        rewrite(localId) { input -> input.copy(lines = input.lines.map { if (it.id == lineId) map(it) else it }) }
    }

    private fun observeExchange() {
        val currentStore = store ?: return
        exchangeObserver = viewModelScope.launch {
            currentStore.exchangeChanges().collect {
                writes.withLock {
                    if (store !== currentStore) return@withLock
                    val profile = session ?: return@withLock
                    val updatedProfile = currentStore.receivedDirectory(profile, Instant.now())
                    session = updatedProfile
                    currentStore.reconcileReports(updatedProfile)
                    exchange = currentStore.exchangeState()
                    refreshDeliveryState(currentStore)
                }
            }
        }
    }

    fun openNight() {
        night(Instant.now())?.let { open(it.report.id) }
    }

    suspend fun openNotification(binding: FieldBinding, token: String, splitReports: Boolean): FieldNoticeNavigation = writes.withLock {
        val opened = store ?: return@withLock FieldNoticeNavigation.HANDLED
        navigateFieldNotification(opened, binding, token, splitReports)
    }

    fun navigate(destination: EntryPage) {
        page = destination
        if (assignments.fromAssignment) editor = null
        assignments.fromAssignment = false
        assignments.choice = null
        assignments.inlineAssignment = null
        if (destination == EntryPage.ASSIGNMENTS) {
            showReport = false
            editor = null
        }
        if (destination == EntryPage.REPORTS) showReport = false
        if (destination == EntryPage.NON_PROJECT) selected = null
        acceptedRepair.reset()
    }

    fun open(id: String) {
        if (selected != id) {
            acceptedRepair.reset()
            hoursText = reports.find { it.report.id == id }?.report?.hours.orEmpty()
            editor = null
        }
        selected = id
        assignments.fromAssignment = false
        if (current?.report?.isNonProject == true) {
            page = EntryPage.NON_PROJECT
            showReport = false
            message = null
            return
        }
        page = EntryPage.REPORTS
        showReport = true
        message = null
    }

    fun showList() {
        acceptedRepair.reset()
        if (assignments.fromAssignment && assignmentsVisible) page = EntryPage.ASSIGNMENTS
        assignments.fromAssignment = false
        showReport = false
    }

    internal fun showAssignment(opened: OfflineReportStore.AssignmentTarget, inline: Boolean = false) {
        open(opened.report.report.id)
        assignments.fromAssignment = true
        assignments.inlineAssignment = null
        val line = opened.line
        if (line != null && opened.report.report.status != ReportStatus.ACCEPTED) {
            beginLine(line, assignmentDraft = opened.pending)
            if (inline) {
                assignments.inlineAssignment = line.assignmentIdentity()
                page = EntryPage.ASSIGNMENTS
                showReport = false
            }
        } else if (line == null) {
            message = "В эту смену работа из задания не добавлена. Отчёт уже подан или принят."
        }
    }
    fun showWholeAssignmentReport() {
        assignments.inlineAssignment = null
        page = EntryPage.REPORTS
        showReport = true
    }

    fun closeInlineAssignment() {
        editor = null
        assignments.inlineAssignment = null
        assignments.fromAssignment = false
    }

    internal fun assignmentKind(local: LocalReport, line: WorkLine, profile: FieldSession): EntryWork? =
        profile.work(line.workTypeId) ?: assignments.workFor(local.report, line, profile.companyZone)?.let { work ->
            work.kind?.let { kind -> EntryWork(kind.id, work.name, work.unitId,
                kind.variants.map { EntryChoice(it.id, it.name) }, requiresPlace = kind.requiresLocation,
                requiresMaterial = kind.requiresMaterials) }
        }

    fun startReport(open: Boolean) { creating = open }

    fun create(site: EntrySite?, name: String) {
        val profile = session ?: return
        val placement = ReportPlacement(profile.companyZone, site?.id, site?.zone, if (site == null) name.trim() else null)
        val date = Instant.now().atZone(site?.zone ?: profile.companyZone).toLocalDate()
        runWrite {
            val existing = reports.firstOrNull {
                it.report.constructionId == site?.id?.toString() &&
                    it.report.unlistedSiteName == placement.unlistedSiteName &&
                    it.report.date == date.toString() && it.report.shift == Shift.DAY
            }
            val saved = existing ?: create(UUID.randomUUID(), ReportInput(placement, date), action())
            refresh(this)
            creating = false
            open(saved.report.id)
        }
    }

    fun changeKey(date: LocalDate, shift: Shift) {
        val id = selected ?: return
        runWrite { rewrite(id) { it.copy(date = date, shift = shift) } }
    }

    fun changeHours(value: String) {
        val id = selected ?: return
        hoursText = value
        if (value.isNotBlank() && value.reportHoursOrNull() == null) return
        runWrite(quiet = true) {
            rewrite(id) { it.copy(hours = value.trim().ifEmpty { null }) }
        }
    }

    fun beginLine(row: WorkLine? = null, assignmentDraft: Boolean = false) {
        showReport = true
        editor = if (row == null) LineEditor(WorkLine(id = UUID.randomUUID().toString()))
        else LineEditor(row, existing = true, step = WorkStep.DETAILS,
            assignmentOrigin = row.takeIf { it.assignmentIdentity() != null }, assignmentDraft = assignmentDraft, levelChosen = true)
    }

    fun search(query: String) { editor = editor?.copy(query = query) }
    fun source(source: WorkSource) { editor = editor?.copy(source = source) }

    fun chooseWork(kind: EntryWork?) {
        val active = editor ?: return
        editor = active.copy(
            line = active.line.withWork(kind),
            step = WorkStep.DETAILS,
            errors = emptyList(),
        )
    }

    fun chooseReplacementAssignment(work: FieldAssignmentWork) {
        val active = editor ?: return
        if (!work.isExtra || !work.canTransfer || work.assignmentProof == null) return
        val line = active.line.copy(workTypeId = work.workTypeId, unitId = work.unitId, sectionId = work.sectionId,
            variantId = active.line.variantId.takeIf { active.line.workTypeId == work.workTypeId },
            volume = active.line.volume.takeIf { active.line.unitId == work.unitId },
            dailyAssignmentId = work.dailyAssignmentId, assignmentScheduleWorkId = null, assignmentProof = work.assignmentProof,
            assignmentName = work.name, extraAssignment = true)
        editor = active.copy(line = line, assignmentOrigin = line, step = WorkStep.DETAILS, levelChosen = true,
            errors = emptyList())
    }

    fun changeLine(line: WorkLine) { editor = editor?.copy(line = line, errors = emptyList()) }

    fun selectLineLevel(level: String) {
        val active = editor ?: return
        val section = level.takeUnless { it == WHOLE_SITE_LEVEL }
        editor = active.copy(line = active.line.copy(sectionId = section), levelChosen = true, errors = emptyList())
    }

    fun swapLineWork() {
        editor = editor?.copy(step = WorkStep.PICK, errors = emptyList())
    }

    fun removeLine(lineId: String) {
        if (acceptedRepair.update { rows -> rows.filterNot { it.id == lineId } }) return
        val local = current ?: return
        val row = local.lines.find { it.id == lineId } ?: return
        val owner = session?.owner ?: return
        runWrite(scheduleExchange = true) {
            rewrite(local.report.id) { input -> input.copy(lines = input.lines.filterNot { it.id == lineId }) }
            withContext(Dispatchers.IO) {
                val files = LocalPhotoFiles(getApplication(), owner)
                row.photos.forEach { files.photo(it.id).delete() }
            }
        }
    }

    fun backFromLine() {
        val active = editor ?: return
        editor = when {
            active.step == WorkStep.PICK && active.existing -> active.copy(step = WorkStep.DETAILS)
            active.step == WorkStep.EXTRAS -> active.copy(step = WorkStep.DETAILS)
            active.step == WorkStep.DETAILS && !active.existing -> active.copy(step = WorkStep.PICK)
            else -> null
        }
    }

    fun nextLine() {
        val active = editor ?: return
        val local = current ?: return
        val edited = if (active.assignmentOrigin?.let(active.line::sameAssignmentDetails) != false) active.line
            else active.line.withoutAssignment()
        val profile = session ?: return
        val missing = profile.missing(edited, assignmentKind(local, edited, profile)) +
            if (active.missingLevel(profile.siteForReport(local.report))) listOf("Раздел стройки") else emptyList()
        if (missing.isNotEmpty()) {
            editor = active.copy(errors = missing)
            return
        }
        if (active.step == WorkStep.DETAILS) {
            editor = active.copy(step = WorkStep.EXTRAS)
            return
        }
        val line = edited.copy(
            customName = active.line.customName?.trim(),
            materials = active.line.materials.filter { it.nomenclatureId != null || !it.note.isNullOrBlank() },
        )
        if (acceptedRepair.update { rows ->
            if (active.existing) rows.map { if (it.id == line.id) line else it } else rows + line
        }) {
            editor = null
            return
        }
        runWrite(scheduleExchange = active.assignmentDraft) {
            if (active.assignmentDraft) saveAssignment(local.report.id, line, action())
            else rewrite(local.report.id) { input ->
                val lines = if (active.existing) input.lines.map { if (it.id == line.id) line else it }
                else input.lines + line
                input.copy(lines = lines)
            }
            editor = null
        }
    }

    fun submit() {
        val report = current ?: return
        val profile = session ?: return
        val enteredHours = hoursText.trim()
        if (enteredHours.reportHoursOrNull() == null) {
            message = "Укажите часы смены от 0 до 24 с точностью до сотых."
            return
        }
        if (report.lines.isEmpty()) {
            message = "Добавьте хотя бы одну работу."
            return
        }
        if (realBinding && report.report.constructionId != null && report.lines.any(WorkLine::needsCatalogMapping)) {
            beginCatalogMapping(report.report.id)
            return
        }
        val incomplete = report.lines.firstOrNull { profile.missing(it).isNotEmpty() }
        if (incomplete != null) {
            message = "Проверьте работу «${profile.lineName(incomplete)}»: ${profile.missing(incomplete).joinToString()}."
            return
        }
        runWrite(scheduleExchange = true) {
            val id = UUID.fromString(report.report.id)
            // Допустимый ввод часов уже записан через changeHours. Подача использует актуальную строку Room.
            val saved = requireNotNull(this.report(id))
            check(saved.report.hours.orEmpty().reportHoursOrNull() != null) {
                "Укажите часы смены от 0 до 24 с точностью до сотых."
            }
            submit(id, saved.report.revision, action())
        }
    }

    internal fun runWrite(
        quiet: Boolean = false,
        scheduleExchange: Boolean = false,
        block: suspend OfflineReportStore.() -> Unit,
    ) {
        val openStore = store ?: return
        if (!quiet && saving) return
        if (!quiet) saving = true
        viewModelScope.launch {
            writes.withLock {
                try {
                    if (store !== openStore) return@withLock
                    if (!quiet) message = null
                    openStore.block()
                    refresh(openStore)
                    if (scheduleExchange && realBinding) session?.let { exchangeSchedule().request(it.owner, afterLocalWrite = true) }
                } catch (error: CancellationException) {
                    throw error
                } catch (error: IllegalStateException) {
                    message = error.message ?: "Не удалось сохранить отчёт."
                } catch (_: Exception) {
                    message = "Не удалось сохранить отчёт на телефоне. Повторите действие."
                } finally {
                    if (!quiet) saving = false
                }
            }
        }
    }

    fun addPhoto(reportId: String, lineId: String, uri: Uri, capture: java.io.File? = null) {
        val owner = session?.owner ?: return
        val limits = photoLimits ?: return
        runWrite(scheduleExchange = true) {
            val source = requireNotNull(report(UUID.fromString(reportId)))
            val line = source.lines.first { it.id == lineId }
            check(line.photos.size < limits.count) { limits.countText }
            val photo = QueuedPhoto(UUID.randomUUID().toString(), reportId, lineId)
            val app = getApplication<Application>()
            val storage = LocalPhotoFiles(app, owner)
            val name = try {
                withContext(Dispatchers.IO) {
                    storage.import(photo.id, uri, limits.maxBytes)
                    if (capture != null) "Снимок.jpg" else app.contentResolver.query(uri,
                        arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
                        if (cursor.moveToFirst()) cursor.getString(0) else null
                    }?.filterNot(Char::isISOControl)?.take(255) ?: "Снимок.jpg"
                }
            } catch (failure: java.io.IOException) {
                error(failure.message ?: "Не удалось сохранить снимок.")
            } finally {
                capture?.delete()
            }
            rewrite(reportId, addedPhoto = photo) { old ->
                old.copy(lines = old.lines.map { if (it.id != lineId) it else
                    it.copy(photos = it.photos + WorkPhotoDeclaration(photo.id, name)) })
            }
        }
    }

    fun removePhoto(reportId: String, lineId: String, id: String) {
        val owner = session?.owner ?: return
        runWrite(scheduleExchange = true) {
            rewrite(reportId, removedPhoto = id) { old -> old.copy(lines = old.lines.map { line ->
                if (line.id != lineId) line else line.copy(photos = line.photos.filterNot { it.id == id })
            }) }
            withContext(Dispatchers.IO) { LocalPhotoFiles(getApplication(), owner).photo(id).delete() }
        }
    }

    private suspend fun OfflineReportStore.rewrite(id: String, addedPhoto: QueuedPhoto? = null, removedPhoto: String? = null,
        transform: (ReportInput) -> ReportInput): LocalReport {
        val uuid = UUID.fromString(id)
        val current = requireNotNull(report(uuid))
        val record = current.report
        val old = current.input()
        val next = transform(old)
        return if (old == next) current else editWithPhotos(uuid, record.revision, next, action(), addedPhoto, removedPhoto)
    }

    internal suspend fun refreshDeliveryState(currentStore: OfflineReportStore) {
        deliveries = currentStore.deliveryStates().associateBy { it.reportId }
        refresh(currentStore)
    }

    internal suspend fun refresh(currentStore: OfflineReportStore) {
        nonProjectAssignments = currentStore.nonProjectSnapshots()
        val previous = current?.report?.hours
        reports = currentStore.reports()
        hoursText = refreshedHours(hoursText, previous, current?.report?.hours)
        pendingIds = currentStore.pendingActions().mapTo(mutableSetOf()) { it.reportId }
        acceptedRepair.closedIds = currentStore.knownClosedReports()
        photoLimits = currentStore.photoLimits()
        photoQueue = currentStore.photoQueue()
        assignments.refresh(currentStore)
    }

    fun loadNonProjectAssignments(date: LocalDate) = runWrite(quiet = true, scheduleExchange = true) {
        requestNonProject(date.toString())
    }

    fun changeNonProjectDraft(draft: NonProjectDraft) {
        val openStore = store ?: return
        if (saving) return
        nonProjectDrafts = nonProjectDrafts - draft.key + (draft.key to draft)
        viewModelScope.launch {
            writes.withLock {
                if (store !== openStore || nonProjectDrafts[draft.key] !== draft) return@withLock
                try {
                    openStore.persistNonProjectDraft(draft)
                } catch (error: CancellationException) {
                    throw error
                } catch (_: Exception) {
                    message = "Не удалось сохранить незавершённый ввод на телефоне."
                }
            }
        }
    }

    internal suspend fun OfflineReportStore.applyReviewedDraft(review: RepairReview, profile: FieldSession,
        selected: Set<RepairLineChoice>, takeLocalHours: Boolean, enteredHours: String) {
        val key = review.queue.last().snapshot().report.nonProjectKey
        if (key != null) check(nonProjectDrafts[key] == review.unfinished) {
            "Ввод изменился. Перечитайте отчёт и повторите сверку."
        }
        val resumed = confirmRepairReview(review, profile, action(), selected, takeLocalHours, enteredHours)
        if (resumed != null) nonProjectDrafts = nonProjectDrafts + (resumed.key to resumed)
    }

    fun discardNonProjectDraft(key: String) {
        val profile = session ?: return
        runWrite {
            discardNonProjectDraft(key, profile)
            nonProjectDrafts = nonProjectDrafts - key
        }
    }

    fun saveNonProject(draft: NonProjectDraft, submitNow: Boolean) {
        val date = LocalDate.parse(draft.date)
        val shift = draft.shift
        val hours = draft.hours
        val lines = draft.lines
        val profile = session ?: return
        val parsed = hours.reportHoursOrNull()
        if (hours.isNotBlank() && parsed == null || submitNow && parsed == null) {
            message = "Укажите часы смены от 0 до 24 с точностью до сотых."
            return
        }
        if (submitNow && lines.isEmpty()) {
            message = "Добавьте хотя бы одну работу."
            return
        }
        lines.nonProjectLineError()?.let {
            message = it
            return
        }
        runWrite(scheduleExchange = true) {
            finishNonProjectDraft(draft.key) {
                val previous = nonProjectReport(draft.date, shift)
                val status = previous?.report?.status
                check(parsed != null || status != ReportStatus.SUBMITTED && status != ReportStatus.ACCEPTED) {
                    "Укажите часы за смену."
                }
                val input = ReportInput(ReportPlacement(profile.companyZone, nonProject = true),
                    date, shift, parsed?.toPlainString(), previous?.report?.note, lines)
                val id = previous?.report?.id?.let(UUID::fromString) ?: UUID.randomUUID()
                val saved = when {
                    previous == null -> create(id, input, action())
                    status == ReportStatus.ACCEPTED -> {
                        check(draft.repair) { "Откройте исправление принятого отчёта." }
                        repairAccepted(previous.copy(report = previous.report.copy(hours = input.hours), lines = lines), action())
                    }
                    else -> edit(id, previous.report.revision, input, action())
                }
                if (submitNow) submit(id, saved.report.revision, action())
            }
            nonProjectDrafts = nonProjectDrafts - draft.key
        }
    }

    internal fun action() = LocalAction(UUID.randomUUID(), Instant.now())

    override fun onCleared() {
        exchangeObserver?.cancel()
        store?.close()
    }
}
