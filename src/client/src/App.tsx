import { BrowserRouter, Routes, Route } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ThemeProvider } from '@/shared/ui/ThemeProvider';
import { useLocale } from '@/shared/hooks/useLocale';
import { useAuth } from '@/shared/hooks/useAuth';
import { useAccess } from '@/shared/api/access';
import { DEFAULT_CURRENCY, setFormatCurrency } from '@/shared/format/format';
import { setCompanyTimeZone } from '@/shared/format/companyDay';
import { LocaleProvider } from '@/shared/ui/LocaleProvider';
import { ErrorBoundary } from '@/shared/ui/ErrorBoundary';
import { NavigationGuardProvider } from '@/shared/ui/NavigationGuardProvider';
import { BrandIconLinks } from '@/shared/ui/BrandIconLinks';
import { HistoryLayersHost } from '@/shared/ui/historyLayers';
import { DocumentTitleManager } from '@/shared/ui/DocumentTitleManager';
import { SnackbarProvider } from '@/shared/ui/SnackbarProvider';
import { BugReportProvider } from '@/shared/ui/BugReportProvider';
import { AuthProvider } from '@/shared/ui/AuthProvider';
import { ProtectedRoute, RequireAccess } from '@/shared/ui/ProtectedRoute';
import { EntryRedirect } from '@/shared/ui/EntryRedirect';
import { HomePage } from '@/features/home/HomePage';
import { AppShell } from '@/shared/ui/AppShell';
import { LoginPage } from '@/features/catalog/LoginPage';
import { DocumentTypesPage } from '@/features/settings/DocumentTypesPage';
import { TemplatesPage } from '@/features/templates/TemplatesPage';
import { DocumentSetsPage } from '@/features/document-sets/DocumentSetsPage';
import { OnecNomenclaturePage } from '@/features/common-data/onec/OnecNomenclaturePage';
import { SystemCommonDataPage } from '@/features/common-data/SystemCommonDataPage';
import { ClassificationTreesPage } from '@/features/common-data/ClassificationTreesPage';
import { EmployeesPage } from '@/features/employees/EmployeesPage';
import { SettingsPage } from '@/features/settings/SettingsPage';
import { PrimitiveTypesPage } from '@/features/settings/PrimitiveTypesPage';
import { RecognitionProfilesPage } from '@/features/settings/RecognitionProfilesPage';
import { PrintProfilesPage } from '@/features/settings/PrintProfilesPage';
import { ReconciliationsPage } from '@/features/reconciliations/ReconciliationsPage';
import { PeriodsPage } from '@/features/periods/PeriodsPage';
import { FieldMappingPage } from '@/features/settings/FieldMappingPage';
import { UsersPage } from '@/features/settings/UsersPage';
import { BugReportsPage } from '@/features/settings/BugReportsPage';
import { ActivityPage } from '@/features/settings/ActivityPage';
import { RolesPage } from '@/features/settings/RolesPage';
import { DataSetsPage } from '@/features/datasets/DataSetsPage';
import { PdfGroupingEditor } from '@/features/datasets/PdfGroupingEditor';
import { QualityDocsPage } from '@/features/quality-docs/QualityDocsPage';
import { InvoicesPage } from '@/features/costs/InvoicesPage';
import { PurchaseRequestsPage } from '@/features/costs/requests/PurchaseRequestsPage';
import { SiteCostsPage } from '@/features/costs/SiteCostsPage';
import { WaybillsPage } from '@/features/costs/WaybillsPage';
import { TablePage } from '@/features/tables/TablePage';
import { EstimatesPage } from '@/features/planning/estimates/EstimatesPage';
import { OffersPage } from '@/features/planning/offers/OffersPage';
import { PriceListPage } from '@/features/planning/pricelist/PriceListPage';
import { CompanyCalendarPage } from '@/features/planning/calendars/CompanyCalendarPage';
import { RateMatchesPage } from '@/features/planning/estimates/RateMatchesPage';
import { ReviewQueuePage } from '@/features/work/review/ReviewQueuePage';
import { DailyAssignmentsPage } from '@/features/work/daily-assignments/DailyAssignmentsPage';
import { MyAssignmentsPage } from '@/features/work/daily-assignments/MyAssignmentsPage';
import { UnlistedReportPage } from '@/features/work/review/UnlistedReportPage';
import { SummaryPage } from '@/features/work/summary/SummaryPage';
import { MyReportsPage } from '@/features/work/entry/MyReportsPage';
import { ReportForm } from '@/features/work/entry/ReportForm';
import { ReportCard } from '@/features/work/review/ReportCard';
import { WORK_REVIEW_REPORT_PERMISSIONS } from '@/shared/api/work';
import { WORK_UNLISTED_PERMISSIONS } from '@/shared/api/workUnlisted';
import { ProfilePage } from '@/features/account/ProfilePage';
import { ForgotPasswordPage } from '@/features/auth/ForgotPasswordPage';
import { ResetPasswordPage } from '@/features/auth/ResetPasswordPage';
import { ConfirmEmailPage } from '@/features/auth/ConfirmEmailPage';
import { ConfirmEmailChangePage } from '@/features/auth/ConfirmEmailChangePage';
import { useDropMissGuard } from '@/shared/ui/fileDrop';

const queryClient = new QueryClient({
  defaultOptions: { queries: { staleTime: 30_000, retry: 1 } },
});

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        {/* Тема и язык — НИЖЕ входа в систему (issue #953): их хранит сервер, и спросить их можно
            только у вошедшего. До ответа показывается зеркало в браузере, поэтому страница входа
            и первый кадр выглядят как прежде. */}
        <ThemeProvider>
        <LocaleProvider>
        <SnackbarProvider>
        {/* Выше корневой границы ошибок намеренно (issue #834): поймав сбой, граница РАЗМОНТИРУЕТ
            своих детей — окажись форма внутри, кнопка «Сообщить об ошибке» пропала бы ровно на том
            экране, ради которого она и заведена. */}
        <BugReportProvider>
        <BrowserRouter>
          <ErrorBoundary variant="page" allowReload>
          <NavigationGuardProvider>
          <DocumentTitleManager>
          <BrandIconLinks />
          {/* Где мы в истории — для «Назад», закрывающей верхний слой на телефоне (issue #1418). */}
          <HistoryLayersHost />
          <AppRoutes />
          </DocumentTitleManager>
          </NavigationGuardProvider>
          </ErrorBoundary>
        </BrowserRouter>
        </BugReportProvider>
        </SnackbarProvider>
        </LocaleProvider>
        </ThemeProvider>
      </AuthProvider>
    </QueryClientProvider>
  );
}

/**
 * Маршруты — отдельным компонентом, который ЧИТАЕТ язык форматирования (задача N2, issue #1103).
 *
 * Форматтер (`shared/format`) — чистые функции: о смене языка React от них не узнаёт, и экран,
 * открытый в эту минуту, остался бы в прежнем формате до первой своей перерисовки. Подписка здесь
 * перерисовывает всё дерево страниц разом — без перемонтирования, то есть набранное в формах цело.
 */
function AppRoutes() {
  // Файл, отпущенный мимо цели, не открывается вместо страницы (issue #1093).
  useDropMissGuard();
  useLocale();
  // Валюта учёта (issue #1248) — форматтеру ПРЯМО В РЕНДЕРЕ, как язык у `LocaleProvider`: эффект
  // сработал бы после отрисовки страниц, и кадр со сменой нарисовался бы прежним знаком. Вызов
  // повторяемый: то же значение ничего не меняет. Пока валюта не известна вовсе (новый браузер, зеркала
  // нет), страницы не рисуются — см. `ProtectedRoute`. Как и со сменой языка, компонент, который
  // не перерисовался, держит прежний знак до своей перерисовки; сменить валюту при этом можно
  // только на экземпляре без единого документа.
  const { user } = useAuth();
  // Ответ без валюты — сервер старше настройки: у него рубль зашит, и это тоже ответ. Без него
  // клиент новее сервера ждал бы валюту при каждой загрузке, так её и не узнав.
  const access = useAccess(!!user).data;
  if (access) setFormatCurrency(access.accounting?.currency ?? DEFAULT_CURRENCY);
  // Пояс компании (issue #1463) — тем же путём: «сегодня» в календаре — день компании.
  if (access) setCompanyTimeZone(access.company?.timeZone);
  return (
    <Routes>
      <Route path="/login" element={<LoginPage />} />
      <Route path="/forgot-password" element={<ForgotPasswordPage />} />
      <Route path="/reset-password" element={<ResetPasswordPage />} />
      <Route path="/confirm-email" element={<ConfirmEmailPage />} />
      <Route path="/confirm-email-change" element={<ConfirmEmailChangePage />} />
      <Route element={<ProtectedRoute />}>
        <Route element={<AppShell />}>
          {/* Страница входа — по доступу и пространству (plan-02, ТЗ AUTH-16.1), а не «Стройки» всем. */}
          <Route index element={<EntryRedirect />} />
          <Route path="home" element={<HomePage />} />
          <Route path="document-sets/*" element={<DocumentSetsPage />} />
          {/* Свой профиль — без права: он и есть «своё» (см. корзину личных адресов). */}
          <Route path="profile" element={<ProfilePage />} />
          <Route element={<RequireAccess />}>
            <Route path="common-data" element={<SystemCommonDataPage />} />
            <Route path="common-data/classification-trees" element={<ClassificationTreesPage />} />
            <Route path="common-data/onec-nomenclature" element={<OnecNomenclaturePage />} />
            <Route path="employees" element={<EmployeesPage />} />
            <Route path="datasets" element={<DataSetsPage />} />
            <Route path="datasets/files/:fileId/grouping" element={<PdfGroupingEditor />} />
            <Route path="quality-docs" element={<QualityDocsPage />} />
            <Route path="invoices" element={<InvoicesPage />} />
            <Route path="purchase-requests" element={<PurchaseRequestsPage />} />
            <Route path="waybills" element={<WaybillsPage />} />
            <Route path="site-costs" element={<SiteCostsPage />} />
            {/* Таблица модуля (ТЗ CORE-33). Раздела в навигации у адреса нет, и права на
                маршруте тоже: таблицы разных модулей открываются разными ключами, и ключ
                проверяет сервер по объявлению таблицы — экран показывает его отказ. */}
            <Route path="tables/:address" element={<TablePage />} />
            {/* Та же таблица под готовым представлением модуля: «Реестр счетов» (G4). */}
            <Route path="tables/:address/:view" element={<TablePage />} />
            <Route path="periods" element={<PeriodsPage />} />
            <Route path="estimates/*" element={<EstimatesPage />} />
            <Route path="offers/*" element={<OffersPage />} />
            <Route path="price-list" element={<PriceListPage />} />
            <Route path="production-calendar" element={<CompanyCalendarPage />} />
            <Route path="rate-matches" element={<RateMatchesPage />} />
            <Route path="work-review" element={<ReviewQueuePage />} />
            <Route path="work-summary" element={<SummaryPage />} />
            <Route path="work-daily-assignments" element={<DailyAssignmentsPage />} />
            <Route path="my-assignments" element={<MyAssignmentsPage />} />
            <Route path="my-reports" element={<MyReportsPage />} />
            <Route path="my-reports/:reportId" element={<ReportForm mode="own" />} />
            <Route path="reconciliations" element={<ReconciliationsPage />} />
          </Route>
          <Route element={<RequireAccess additionalPermission={[...WORK_REVIEW_REPORT_PERMISSIONS]} />}>
            <Route path="work-review/:reportId" element={<ReportCard />} />
          </Route>
          <Route element={<RequireAccess additionalPermission={[...WORK_UNLISTED_PERMISSIONS]} />}>
            <Route path="work-review/unlisted/:reportId" element={<UnlistedReportPage />} />
          </Route>
          <Route element={<RequireAccess additionalPermission="work.report.review" />}>
            <Route path="work-review/entry/:reportId" element={<ReportForm mode="entry" />} />
          </Route>
          <Route element={<RequireAccess />}>
            {/* key — чтобы React перемонтировал страницу между двумя маршрутами: без него это
                один экземпляр компонента (тот же тип в той же позиции дерева), и поиск,
                раскрытые группы и восстановленный выбор переезжали с одной страницы на
                другую (issue #782). */}
            <Route path="document-types/*" element={<DocumentTypesPage key="document" kind="Document" />} />
            <Route path="composite-types/*" element={<DocumentTypesPage key="composite" kind="Composite" />} />
            <Route path="templates/*" element={<TemplatesPage />} />
            <Route path="field-types" element={<PrimitiveTypesPage />} />
            <Route path="field-mapping" element={<FieldMappingPage />} />
            <Route path="recognition-profiles" element={<RecognitionProfilesPage />} />
            <Route path="print-profiles" element={<PrintProfilesPage />} />
            <Route path="users" element={<UsersPage />} />
            <Route path="roles" element={<RolesPage />} />
            <Route path="activity" element={<ActivityPage />} />
            <Route path="bug-reports" element={<BugReportsPage />} />
            <Route path="settings" element={<SettingsPage />} />
          </Route>
        </Route>
      </Route>
    </Routes>
  );
}
