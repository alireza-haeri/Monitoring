# ارزیابی متریک‌ها: از رصد فنی به رصد محصول

> **نوع سند:** بررسی و نقشه‌ی راه — هیچ کد اجرایی در این مرحله نوشته یا تغییر داده نشده است.
> **تاریخ:** 2026-10-13 · **شاخه:** `arena/8f0b19bf-wagecore`
> **دامنه:** `Web.Api` (متریک‌های درون‌فرآیندی)، `src/Web.Monitoring` (جمع‌آور)، `Web.Ui` / `Web.Ui.Landing` (کلاینت)، `dbo.Metrics` و کد دامنه.
> **روش:** بازخوانی کد و پیکربندی موجود در مخزن؛ schema جداول `MetricSamples`/`HealthChecks`، مسیر `/metrics`، هندلرهای ۱۰۶ فرمان/کوئری، و ایندکس‌های EF.
> **محدودیت:** در محیط این بررسی `dotnet`، Docker و SQL Server در دسترس نبود؛ هیچ متریکی اجرا یا اندازه‌گیری نشده است. همه‌ی اعداد «رشد داده» تخمینی‌اند و همه‌ی ادعاها مستند به فایل و کلاس مشخص در همین سند هستند.
>
> **وضعیت فاز ۱ (به‌روزرسانی ۲۰۲۶-۱۰-۱۳):** فاز ۱ با همین سند پیاده شد — جزئیات دقیق آنچه ساخته شد در «پیوست ب» پایین سند.

---

## ۰. خلاصه‌ی مدیریتی

**امروز ۱۲ خانواده متریک داریم؛ همه فنی، و صفر متریک کسب‌وکار.** سیستم می‌داند «چند درخواست ۵xx شد» ولی نمی‌داند «چند کسب‌وکار این هفته فیش حقوقی صادر کردند» یا «چقدر پول از قیف پرداخت رد شد».

سه شکاف، مهم‌تر از بقیه‌اند:

| # | شکاف | چرا مهم است |
|---|---|---|
| ۱ | **شکست‌های کسب‌وکاری هیچ‌جا شمرده نمی‌شوند.** `BaseController` شکست‌ها را با **HTTP 200** و بدنه‌ی `Result` برمی‌گرداند، پس نه در `wagecore_http_requests_total{status="2xx"}` دیده می‌شوند و نه در `errors_total` (که فقط استثنا را می‌شمارد). | «اعتبارسنجی رد شد»، «فرمول فعال نیست»، «کارمند پیدا نشد» — یعنی بیشترِ خطاهای واقعی محصول — در داشبورد نامرئی‌اند. |
| ۲ | **قیف محصول کور است.** از OTP تا اشتراک و اولین فیش حقوقی هیچ اعداد تبدیل‌نرخ وجود ندارد. | نمی‌فهمیم کاربر کجا رها می‌کند و آیا تغییرات UX/کد فروش را بالا برده یا پایین. |
| ۳ | **حجم واقعی کار سیستم را نمی‌سنجیم.** نه تعداد فیش صادرشده، نه مجموع مبالغ، نه تعداد کسب‌وکار فعال، نه نرخ خطای محاسبه. | برای ظرفیت‌سنجی، اولویت‌دهی و «آیا محاسبه‌ی حقوق سالم است؟» هیچ عددی نداریم. |

**پیشنهاد (جزئیات در بخش ۴ و ۵):** یک ترکیب دو مسیری —
**الف)** یک recorder سبک برای رخدادهای کسب‌وکاری در `Web.Api` (بدون وابستگی جدید، با همان الگوی `IDatabaseMetricsRecorder` که امروز برای DB وجود دارد) که قیف ورود/اشتراک و هسته‌ی حقوق را می‌شمارد؛
**ب)** یک probe چهارم در `Web.Monitoring` که KPIهای **وضعیت** (اشتراک فعال، فیش‌های این دوره، کسب‌وکار فعال) را با SQL فقط‌خواندنی از دیتابیس اپ می‌خواند و در همان `dbo.MetricSamples` می‌نویسد.

**۴۵ متریک نامزد** در ۹ دسته شناسایی شد؛ فاز ۱ (۱۶ متریک، بیشترین ارزش/کمترین هزینه) در بخش ۵ فهرست شده است.

---

## ۱. وضعیت امروز

### ۱.۱ مسیر داده

```text
Web.Api ──/metrics (Prometheus text, anonymous, rate-limited)──► Web.Monitoring ──bulk insert──► dbo.MetricSamples ──► Grafana (MSSQL)
   │  MetricsCollector (in-process, reset on restart)                    │
   └──/health ───────────────────────────────────────────────────────────┴──► dbo.HealthChecks
```

نقطه‌ی قوت فعلی: هیچ وابستگی بیرونی (بدون OpenTelemetry، بدون `prometheus-net`)؛ خودِ متریک‌ها با یک `StringBuilder` رندر می‌شوند (`Shared.Web/Extensions/Metrics/MetricsCollector.cs`) و جمع‌آور با یک پارسر کوچک آن‌ها را می‌فهمد (`Web.Monitoring/Metrics/PrometheusTextParser.cs`) — پارسر `_bucket` را هم می‌شناسد، پس **histogram از امروز قابل ذخیره است**.

### ۱.۲ متریک‌های موجود (۱۲ خانواده؛ جدول زیر گروه‌بندی‌شده)

| سری | نوع | برچسب | چه می‌گوید |
|---|---|---|---|
| `wagecore_http_requests_total` | counter | `status` (کلاس ۱xx..۵xx) | بار ترافیک |
| `wagecore_http_requests_in_flight` | gauge | — | هم‌زمانی |
| `wagecore_rate_limited_requests_total` | counter | — | رد شدن با ۴۲۹ (سقف ۱۲۰/دقیقه بر IP) |
| `wagecore_http_request_duration_seconds{_sum,_count}` + `_max` | summary | — | میانگین و بدترین تأخیر (بدون صدک) |
| `wagecore_db_commands_total` / `_errors_total` | counter | — | حجم و خطای دیتابیس |
| `wagecore_db_command_duration_seconds{_sum,_count}` + `_max` | summary | — | کندی دیتابیس |
| `wagecore_errors_total` | counter | `type` (نام استثنا) | استثناهای مدیریت‌نشده و ثبت‌شده |
| `wagecore_uptime_seconds` | gauge | — | سن فرآیند |
| `wagecore_process_start_time_seconds` | gauge | — | لحظه‌ی ری‌استارت |

### ۱.۳ محدودیت‌های ساختاری (هر کدام یک شکاف قابل رفع)

| # | محدودیت | شاهد در کد |
|---|---|---|
| ۱ | متریک درخواست‌ها فقط «کلاس وضعیت» را می‌داند، نه **روت** | `HttpMetricsMiddleware` فقط `statusCode` و `duration` را به `EndRequest` می‌دهد؛ `HttpContext` در دسترس است ولی خوانده نمی‌شود |
| ۲ | شکست‌های کسب‌وکاری (Validation/NotFound/Unauthorized در `Result<T>`) هیچ شمارنده‌ای ندارند | `Result<T>.BadResultType` وجود دارد ولی هیچ‌جا مصرف متریکی ندارد |
| ۳ | `errors_total` فقط نوع استثنا را دارد؛ نه عملیات، نه روت | `MetricsCollector.RecordError(errorType)` |
| ۴ | summary بدون bucket ⇒ **صدک (p95/p99) نداریم** | فقط `_sum`، `_count`، `_max` رندر می‌شود |
| ۵ | EF (نوشتن) و Dapper (خواندن) در یک شمارنده‌ی DB ادغام‌اند | `DatabaseMetricsInterceptor` (EF) و `ObservableDbConnection` (Dapper) هر دو `IDatabaseMetricsRecorder` یکسان می‌گیرند |
| ۶ | ۴۰۳ گیت‌ها (پروفایل ناقص / اشتراک غیرفعال) از هر ۴۰۳ دیگری قابل تفکیک نیست | `RequireCompleteProfileFilter`، `RequireActiveSubscriptionFilter` |
| ۷ | منابع فرآیند (CPU/حافظه/GC/ThreadPool) سنجیده نمی‌شوند، در حالی که container سقف دارد (`0.5` CPU و `2GB`) | `Solution Items/docker-compose.yml` |
| ۸ | هیچ سیاست نگهداشت/پاک‌سازی برای `MetricSamples` و `HealthChecks` وجود ندارد | `MonitoringRepository` فقط `INSERT` دارد |
| ۹ | `/metrics` بی‌نام است و بودجه‌ی نرخش با ترافیک کاربران مشترک است | `MapCustomMetrics` با سیاست سراسری rate limit |

---

## ۲. یازده سؤالی که امروز نمی‌توانیم جواب دهیم

| سؤال | چرا امروز ممکن نیست |
|---|---|
| کاربر جدید چقدر اضافه شده؟ | هیچ شمارنده‌ای برای ثبت‌نام نیست |
| چند درصد کاربران بعد از وارد کردن شماره، کد را تأیید می‌کنند؟ | OTP شمارش نمی‌شود |
| چند پرداخت ارسال شده و چند تا تأیید/رد شده؟ | پرداخت‌ها شمرده نمی‌شوند |
| درآمد ماه چقدر بوده؟ | هیچ شمارنده‌ی مبلغی وجود ندارد |
| چند کسب‌وکار همین حالا اشتراک فعال دارند؟ | gauge وضعیت نداریم |
| این هفته چند درصد از فضای پرداخت واقعاً کار کردند (فیش صادر کردند)؟ | نه شمارنده‌ی صدور، نه ستون زمانی روی `PayrollRecords` |
| چند فیش در این دوره صادر/تأیید/پرداخت شده و مجموع خالص چقدر است؟ | همان |
| نرخ خطای محاسبه‌ی حقوق چقدر است و کدام فرمول می‌شکند؟ | `wagecore_errors_total{type}` تا سطح فرمول/کلید قانون نمی‌رود |
| چند ورودی Excel ایمپورت شد و چند ردیف خطا خورد؟ | شمارش نمی‌شود (فقط در لاگ) |
| کدام endpoint کند/خطادار است؟ | برچسب روت نداریم |
| کاربران بلیزر چه خطاهایی می‌بینند؟ | `ClientLogsController` فقط لاگ می‌کند، شمارنده ندارد |

---

## ۳. متریک‌های نامزد

قواعد نام‌گذاری مطابق وضع موجود: پیشوند `wagecore_`، `snake_case`، شمارنده با `_total`، مدت‌زمان با `_seconds`، برچسب‌های کران‌دار (enum/شمارش‌پذیر).

### ۳.۱ شکاف‌های فنی که عیب‌یابی را ممکن می‌کند (پیش‌نیازِ همه‌چیز)

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق | ارزش |
|---|---|---|---|---|
| `wagecore_http_route_requests_total` | counter | `route` (قالب روت، نه مسیر واقعی)، `method`، `status_class` | `Shared.Web/Extensions/Metrics/HttpMetricsMiddleware.cs` — خواندن `context.GetEndpoint() as RouteEndpoint` و `RoutePattern.RawText`؛ fallback `"other"` برای مسیر نامطابق | «کدام endpoint کند/خطادار است» — بزرگ‌ترین شکاف عیب‌یابی امروز |
| `wagecore_http_route_duration_seconds` (+`_sum`,`_count`) و `_max` | summary | `route`, `method` | همان‌جا | پیدا کردن کندترین endpoint |
| `wagecore_http_status_total` | counter | `status` (فقط کدهای مجاز: 200,201,204,400,401,403,404,409,422,429,500,503) | همان‌جا | تفکیک ۴۰۳/۴۰۹/۴۲۹ که امروز همه در «4xx» گم می‌شوند |
| `wagecore_requests_blocked_total` | counter | `gate="profile_incomplete\\|subscription_inactive"` | `Shared.Web/Extensions/RequireCompleteProfileFilter.cs` و `Web.Api/Filters/RequireActiveSubscriptionFilter.cs` | «چند کاربر به‌خاطر اتمام اشتراک بسته شد» — سیگنال محصولی، نه سروری |
| `wagecore_db_commands_by_source_total` | counter | `source="ef\\|dapper"`, `result="ok\\|error"` | `Infrastructure/Persistence/Interceptors/DatabaseMetricsInterceptor.cs` + `ObservableDbConnection.cs` (تفکیک همان interface) | جدا کردن کندی گزارش‌های خواندنی از نوشتن‌ها |
| `wagecore_db_slow_commands_total` | counter | `source` | همان‌جا + آستانه‌ی قابل تنظیم (مثلاً ۵۰۰ms) | ساده‌ترین راه پیدا کردن کوئری دردناک |
| `wagecore_process_working_set_bytes`، `wagecore_process_cpu_seconds_total`، `wagecore_gc_heap_size_bytes`، `wagecore_thread_pool_queue_length` | gauge/counter | — | `MetricsCollector.RenderPrometheusText()` با `Process.GetCurrentProcess()` و `GC.GetTotalMemory` | هشدار ظرفیت؛ امروز سقف ۰.۵ CPU/۲GB کور است |

### ۳.۲ قیف ورود و ثبت‌نام (`api/v1/users`)

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق | سؤال |
|---|---|---|---|---|
| `wagecore_otp_requests_total` | counter | `result="issued\\|reused\\|throttled_window\\|failed"` | `Application/Features/Users/Commands/RequestOtpCommandHandler.cs` (چهار مسیر خروج) | چند کد درخواست شد؛ چند تا به سقف پنجره خورد |
| `wagecore_otp_verifications_total` | counter | `result="success\\|wrong_code\\|expired\\|attempts_exceeded"`، `new_user="true\\|false"` | `VerifyOtpCommandHandler.cs` | تبدیل‌نرخ ورود و تفکیک ثبت‌نام از لاگین |
| `wagecore_otp_resends_total` | counter | — | `ResendOtpCommandHandler.cs` | اصطکاک در دریافت پیامک |
| `wagecore_user_registrations_total` | counter | — | شاخه‌ی `isNewUser` در `VerifyOtpCommandHandler` | رشد کاربر |
| `wagecore_profile_completions_total` | counter | — | `CompleteProfileCommandHandler` | ریزش بین ثبت‌نام و پروفایل کامل |
| `wagecore_registration_gifts_total` | counter | — | `Application/Services/Subscriptions/RegistrationGiftGranter.cs` | هزینه‌ی هدیه‌ی ثبت‌نام |

> نکته: «چند ثانیه طول کشید تا کاربر پروفایل را کامل کند» با متریک **counter** قابل اندازه‌گیری نیست چون ستون زمانی ندارد؛ یا باید در آینده ستون زمانی اضافه شود (تصمیم دامنه‌ای، بخش ۸) یا از `rate()` روی همین شمارنده‌ها استفاده شود.

### ۳.۳ اشتراک، پرداخت و درآمد

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق | سؤال |
|---|---|---|---|---|
| `wagecore_subscription_payments_submitted_total` | counter | `method="offline_receipt\\|free_grant"` | `SubmitSubscriptionPaymentCommandHandler.cs` | حجم تقاضا |
| `wagecore_subscription_payment_amount_rial_total` | counter | `method` | همان‌جا (جمع `AmountDue`) | ارزش پولی جریان‌یافته — **حساس** |
| `wagecore_subscription_payment_decisions_total` | counter | `decision="approved\\|rejected"` | `ApproveSubscriptionPaymentCommandHandler.cs` / `Reject…` | نرخ تأیید و صف بررسی |
| `wagecore_subscription_review_duration_seconds` | summary | — | همان‌جا؛ اختلاف `ReviewedAtUtc − UploadedAtUtc` (هر دو ستون موجودند) | «چند ساعت رسید در انتظار ماند» |
| `wagecore_subscriptions_issued_total` | counter | `kind="paid\\|free_grant\\|gift"` | `Application/Services/Subscriptions/SubscriptionIssuer.cs` | فروش خالص |
| `wagecore_subscription_days_granted_total` | counter | `kind` | همان‌جا (`DurationDays`) | رشد ساده‌ی درآمد بدون واحد پول |
| `wagecore_discount_codes_redeemed_total` | counter | — | `Application/Services/Subscriptions/SubscriptionDiscountResolver.cs` | اثربخشی تخفیف |

### ۳.۴ هسته‌ی محصول: صدور و محاسبه‌ی حقوق

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق | سؤال |
|---|---|---|---|---|
| `wagecore_payroll_calculations_total` | counter | `result="issued\\|updated\\|failed"` | `Application/Services/Payroll/PayrollRecordIssuer.cs` | حجم کار واقعی محصول |
| `wagecore_payroll_calculation_duration_seconds` (+`_sum`,`_count`,`_max`) | summary | — | `Application/Services/Payroll/PayrollCalculationService.cs` | هزینه‌ی محاسبه (NCalc) |
| `wagecore_payroll_formula_evaluations_total` | counter | `formula` (کلیدهای `FormulaKey` — کران‌دار)، `result="ok\\|error"` | همان فایل/`Application/Services/FormulaEvaluator.cs` | کدام فرمول می‌شکند و برای کدام کارگاه |
| `wagecore_payroll_record_transitions_total` | counter | `to="approved\\|paid\\|draft"` | `MarkPayrollRecordAsApprovedCommandHandler.cs`، `MarkPayrollRecordAsPaidCommandHandler.cs`، `RevertPayrollRecordToDraftCommandHandler.cs` | چرخه‌ی پرداخت و برگشت‌ها |
| `wagecore_payroll_net_amount_rial_total` | counter | `event="issued\\|paid"` | مسیر صدور و `MarkAsPaid` (جمع `NetPayableAmount`) | «چقدر پول از سیستم می‌گذرد» |
| `wagecore_payroll_imports_total` | counter | `result="committed\\|rejected"` | `ImportPayrollRecordsCommandHandler.cs` | کیفیت ایمپورت Excel |
| `wagecore_payroll_import_rows_total` | counter | `result="ok\\|error"` | همان‌جا (`succeededCount` و `errors.Count`) | نرخ خطای ردیف‌ها |
| `wagecore_payroll_import_duration_seconds` | summary | — | همان‌جا | کتاب‌کار حجیم = کندی |
| `wagecore_payroll_exports_total` | counter | `format="excel\\|image\\|pdf"` (enum موجود `PayrollExportFormat`) | `ExportPayrollRecordsQueryHandler.cs` | استفاده از فیچر |
| `wagecore_document_render_duration_seconds` | summary | `kind="payroll\\|contract\\|statement"`، `format` | پروducersها در `Infrastructure` (`QuestPDF`/`PDFtoImage`/`ClosedXML`) | رندر PDF/تصویر سنگین است و روی سقف ۰.۵ CPU باید اندازه‌گیری شود |
| `wagecore_payroll_import_template_downloads_total` | counter | — | `GetPayrollImportExcelTemplateQueryHandler.cs` | شروع استفاده از ایمپورت |

### ۳.۵ کیفیت محاسبه و سلامت داده (هشدارهای درست‌بودن — برای سیستم حقوقی حیاتی)

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق | چرا |
|---|---|---|---|---|
| `wagecore_payroll_law_data_missing_total` | counter | `kind="rule\\|formula"` | `PayrollLimitsResolver` / `PayrollCalculationService` وقتی داده‌ی مؤثر پیدا نمی‌شود | سند `current-state.md` هشدار می‌دهد ممکن است فرمول مؤثر وجود نداشته باشد؛ این شمارنده فوراً لو می‌دهد |
| `wagecore_payroll_negative_net_total` | counter | — | مسیر صدور، وقتی `NetPayableAmount < 0` | «فیش حقوقی منفی» = خطای کسب‌وکاری، نه فنی |
| `wagecore_calendar_out_of_range_total` | counter | — | `Infrastructure/Services/PersianCalendarService.cs` (پرتاب `ArgumentOutOfRangeException`) | سال ۱۴۱۶ یک استثنای ۵۰۰ می‌سازد؛ بهتر است شمارنده و هشدار داشته باشد |
| `wagecore_payroll_zero_or_missing_inputs_total` | counter | — | ورودی‌های دوره (`WorkedDaysCount = 0` …) | تشخیص اشتباه ورود داده توسط کاربر |

### ۳.۶ پذیرش و رشد: موجودیت‌های کسب‌وکاری

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق |
|---|---|---|---|
| `wagecore_entities_created_total` | counter | `kind="company\\|workshop\\|department\\|employee\\|bank_account\\|salary_decree\\|company_contract"` | هندلرهای ساخت مربوطه (`Features/Companies\\|Workshops\\|Departments\\|Employees\\|SalaryDecrees\\|CompanyContracts`) |
| `wagecore_employee_lifecycle_total` | counter | `event="hired\\|terminated"` | `CreateEmployee…` / `UpdateEmployee…` |
| `wagecore_contract_statements_total` | counter | `event="submitted\\|approved\\|reverted"` | `CreateCompanyContractStatementCommandHandler` / `MarkCompanyContractStatementAsApproved…` |

### ۳.۷ اعلان‌ها و پیامک (امروز: بی‌صدا)

`SubscriptionSmsNotifier` خطاها را می‌بلعد و لاگ می‌کند؛ `RequestOtpCommandHandler` برعکس، خطای پیامک را به کاربر برمی‌گرداند. یعنی خرابی SMS می‌تواند **ورود کاربران را بشکند** بدون هیچ متریکی.

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق |
|---|---|---|---|
| `wagecore_sms_sends_total` | counter | `template` (۶ قالب کران‌دار: `verification_code, receipt_submitted, payment_approved, payment_rejected, free_subscription, new_receipt_for_review`)، `result="sent\\|failed"` | `Infrastructure/Services/KavenegarSmsService.cs` (یا decorator روی `ISmsService` تا مسیرها پاک بمانند) |
| `wagecore_sms_duration_seconds` | summary | `template` | همان‌جا |
| `wagecore_sms_skipped_total` | counter | `reason="no_phone\\|user_not_found"` | `SubscriptionSmsNotifier.SendAsync` / `SendToUserAsync` |

### ۳.۸ کلاینت (Blazor / Landing)

| سری پیشنهادی | نوع | برچسب‌ها | محل دقیق |
|---|---|---|---|
| `wagecore_client_logs_total` | counter | `level="error\\|warning\\|critical\\|info"`، `source` **نرمال‌شده به whitelist** (مثلاً نام صفحه/کامپوننت) | `Web.Api/Controllers/ClientLogsController.cs` |
| `wagecore_client_log_batch_entries` | gauge/summary | — | همان (اندازه‌ی هر batch؛ هم سوءاستفاده را نشان می‌دهد هم شدت خرابی UI) |
| `wagecore_landing_plans_cache_total` | counter | `result="hit\\|refreshed\\|fallback"` | `Web.Ui.Landing/Services/SubscriptionPlansService.cs` — **توجه:** این پروژه `/metrics` ندارد؛ پیاده‌سازی نیاز به endpoint جدید در Landing دارد (تصمیم بخش ۸) |

### ۳.۹ KPIهای «وضعیت» (gauge — مسیر B، بخش ۴.۳)

این‌ها رخداد نیستند؛ **حالِ سیستم** در لحظه‌ی نمونه‌گیری‌اند. اگر با counter قابل‌اعتماد ذاتاً ریست‌شونده بسازیم‌شان، بازه‌های بلند خطا می‌گیرند؛ پس بهتر است probe مانیتور مستقیماً از دیتابیس اپ بخواند:

| سری پیشنهادی | کوئری (خلاصه) | ایندکس موجود؟ |
|---|---|---|
| `wagecore_kpi_active_subscriptions` | `COUNT(*) FROM dbo.Subscriptions WHERE StartAtUtc <= SYSUTCDATETIME() AND EndAtUtc > SYSUTCDATETIME()` | ✅ `(UserId, StartAtUtc, EndAtUtc)` |
| `wagecore_kpi_expiring_within_7d` | همان با `EndAtUtc < DATEADD(day,7,…)` | ✅ |
| `wagecore_kpi_pending_payments` / `wagecore_kpi_oldest_pending_payment_hours` | `dbo.SubscriptionPayments WHERE Status = Pending` | ✅ `(Status)` |
| `wagecore_kpi_users{state}` | `Users` + وجود پروفایل/اشتراک فعال | ⚠ نیازمند بررسی |
| `wagecore_kpi_companies` / `_workshops` / `_departments` / `_employees{state="employed\\|terminated"}` | `COUNT(*)` روی هر جدول | ✅ برای بیشترشان |
| `wagecore_kpi_payslips_current_period{status="draft\\|approved\\|paid"}` | `PayrollRecords WHERE PeriodStart = @periodStart` | ⚠ **ایندکس وجود ندارد** روی `(PeriodStart)`؛ با رشد سالانه باید اضافه شود یا probe کم‌تکرار اجرا شود |
| `wagecore_kpi_payslips_net_current_period_rial` | `SUM(NetPayableAmount)` همان بازه | همان ⚠ |
| `wagecore_kpi_eligible_employees_without_payslip` | همان منطق `GetManagerDashboardQueryHandler` (کارمند Employed بدون فیش دوره) | همان ⚠ |
| `wagecore_kpi_active_workspaces_7d` | شمارش کارگاه‌هایی که در ۷ روز گذشته رکورد جدید ثبت کرده‌اند | ❌ **غیرممکن**: `PayrollRecord`/`Employee`/`Company` ستون زمانی ندارند (بخش ۸، تصمیم ۳) |

---

## ۴. معماری پیشنهادی

### ۴.۱ سه مسیر، یک انتخاب

| | **A) شمارنده‌ی درون‌فرآیندی در API** | **B) probe وضعیت در مانیتور (SQL)** | **C) تغییر در `/metrics`** |
|---|---|---|---|
| چه چیزی را می‌سنجد | رخدادها (ثبت‌نام، پرداخت، صدور فیش، خطا) | حال (اشتراک فعال، صف بررسی، پوشش فیش) | حفاظت از مسیر موجود |
| محل | `Web.Api` + `Application` | `src/Web.Monitoring` | `Shared.Web` + `ProbeHttpClient` |
| تغییر دیتابیس اپ | ندارد | ندارد (فقط SELECT) | ندارد |
| دقت زمانی | ثانیه‌ای | هر بازه‌ی probe (مثلاً ۵ دقیقه) | — |
| بازگشت‌پذیری | ریست با ری‌استارت (طبیعیِ Prometheus) | همیشه‌ی‌جا (snapshot) | — |
| هزینه | متوسط (تزریق در هندلرها) | کم کد، متوسط عملیات (لاگین DB، کوپلینگ به schema) | کم |
| ریسک | کاردینالیتی/PII اگر بی‌دقت باشد | دسترسی خواندنی؛ شکستن با migration | احتمال شکستن probe اگر فراموش شود |
| افشا | روی `/metrics` **بی‌نام** می‌رود ⚠ | هیچ چیز عمومی افشا نمی‌شود ✅ | حل مسئله‌ی افشا ✅ |

**پیشنهاد:** A برای رخدادها، B برای KPIهای وضعیت، C هم لازم است (بخش ۴.۴).

### ۴.۲ جزئیات مسیر A

الگوی موجود را دقیقاً تکرار می‌کنیم: `IDatabaseMetricsRecorder` امروز در `Shared.Kernel/Abstractions` تعریف شده، `MetricsCollector` در `Shared.Web` پیاده‌اش می‌کند و `Web.Api` ثبتش می‌کند؛ `Application` هیچ‌گاه به `Shared.Web` ارجاع نمی‌دهد.

```text
Shared.Kernel/Abstractions/IBusinessMetricsRecorder.cs     ← عقدِ جدید (فقط Shared.Kernel)
        ├── NullBusinessMetricsRecorder.cs                  ← پیاده‌سازی خالی (تست‌ها/هاست‌های دیگر)
        └── Shared.Web/.../MetricsCollector.cs              ← پیاده‌سازی واقعی (رندر Prometheus)
```

- امضاهای پیشنهادی (کم‌تعداد و مقصودمحور، نه `Record(string name, …)` عمومی که هر برچسبی را باز می‌گذارد):

```csharp
public interface IBusinessMetricsRecorder
{
    void RecordEvent(string @event);                                  // wagecore_business_events_total
    void RecordOperation(string operation, string result);            // wagecore_business_operations_total
    void RecordAmount(string kind, decimal rial);                     // wagecore_business_amount_rial_total
    void RecordDuration(string operation, TimeSpan duration);         // wagecore_business_operation_duration_seconds
}
```

- **یک قلاب طلایی:** `Shared.Application/Behaviors/ValidationBehavior.cs` تنها behavior موجود است و **همه‌ی** ۱۰۶ فرمان/کوئری از آن می‌گذرد. افزودن یک behavior دوم (`MetricsBehavior`) یعنی:
  - `wagecore_business_requests_total{request="CreateEmployee", result="ok|validation|notfound|generalfailure|unauthorized"}` — برچسب از `Result<T>.BadResultType` که امروز بی‌استفاده است؛
  - `wagecore_business_request_duration_seconds{request}` — مدت هر use case.
  - این یک تغییر، **شکاف ۱ بخش ۰** را کامل می‌بندد: شکست‌های HTTP-200 برای هر عملیاتی قابل شمارش می‌شوند. کلید `request` = نام نوع کلاس (`CreateEmployeeCommand` → `CreateEmployee`)، مجموعه‌ی کران‌دار (۱۰۶ مقدار).
- ثبت: `MetricsBehavior` باید در `Shared.Application/Extensions/MediatRGlobalBehaviors.cs` **پیش از `ValidationBehavior`** ثبت شود (ترتیب ثبت = ترتیب اجرا، بیرونی‌ترین اول). اگر بعد از آن ثبت شود، `ValidationBehavior` با بازگرداندن زودهنگامِ نتیجه، `next()` را صدا نمی‌زند و **خطاهای اعتبارسنجی هرگز شمرده نمی‌شوند** — دقیقاً همان شکافی که می‌خواهیم ببندیم.
- در `Application/DependencyInjection` هم `NullBusinessMetricsRecorder` به‌عنوان پیش‌فرض ثبت می‌شود تا تست‌های Application نشکنند؛ `Web.Api/Program.cs` پیاده‌سازی واقعی را کنار `ConfigureMetrics()` جایگزین می‌کند.
- تست‌ها: الگوی موجود (`tests/Shared.Web.Tests /Metrics/MetricsCollectorTests.cs` برای رندر، `tests/Integration.Tests/Api/MetricsEndpointTests.cs` برای حضور خانواده‌ها روی `/metrics`, و NSubstitute جای `IBusinessMetricsRecorder` در تست‌های Application).

### ۴.۳ جزئیات مسیر B (probe چهارم)

- یک `ProbeOptions` جدید با `IntervalSeconds` مثلاً ۳۰۰ (۵ دقیقه) و `InitialDelaySeconds` متفاوت از دو probe دیگر (استگر موجود را به‌هم نزند — قاعده‌ی فعلی: اختلاف، مضرب بازه‌ی کوچک‌تر نباشد).
- یک connection string جداگانه و **فقط‌خواندنی** (`Monitoring:KpiConnectionString`) به دیتابیس اپ؛ از یک لاگین `db_datareader` استفاده شود، نه کاربر اپ.
- هر KPI یک ردیف در همان `dbo.MetricSamples` با `MetricType = 'gauge'`؛ استفاده‌ی مجدد از `MonitoringRepository.WriteMetricsAsync` (bulk copy) بدون هیچ تغییری در schema.
- یک کوئری خراب = یک probe خراب، نه مانیتور خراب: `MonitoredBackgroundService` امروز خطا را می‌گیرد و در `/health` نشان می‌دهد (الگوی موجود ✅).
- هزینه‌ی کوپلینگ: نام جدول/ستون دامنه در مانیتور **تکرار** می‌شود. توصیه: همه‌ی کوئری‌ها در یک فایل (`Storage/BusinessKpiQueries.cs`) با کامنت «اگر schema عوض شد اینجا را هم عوض کن» و یک تست که اسکیمای موردانتظار را با کوئری `INFORMATION_SCHEMA` چک کند (مثل همان رویکرد verify-schema در داشبورد).

### ۴.۴ امنیت: امروز `/metrics` بی‌نام است

`MapCustomMetrics` هیچ احراز هویتی ندارد (فقط rate limit). افزودن `wagecore_subscription_payment_amount_rial_total` یا KPIهای کسب‌وکار روی همین endpoint یعنی **افشای عمومی درآمد، تعداد مشتری و حجم پول** — یک نشتی رقابتی. سه گزینه:

| گزینه | کار لازم | ارزیابی |
|---|---|---|
| **۱. توکن مشترک** روی `/metrics` (هدر دلخواه یا Bearer)، با تنظیم `Metrics:Token` در API و افزودن هدر در `ProbeHttpClient` | ~۲۰ خط + یک فیلد تنظیمات در مانیتور | **پیشنهادی**: `/health` بی‌نام می‌ماند (بارانسنج/LB)، `/metrics` فقط برای اسکرپر |
| ۲. محدودسازی شبکه‌ای (IIS/reverse proxy) | خارج از کد | مکمل خوب گزینه ۱، ولی در مخزن قابل‌تأیید نیست |
| ۳. فقط مسیر B برای متریک‌های حساس | هیچ تغییری در API | ساده‌ترین، ولی متریک‌های قیف (OTP/پرداخت) را حذف می‌کند |

> اگر گزینه ۱ پذیرفته نشود، حداقل مبالغ پولی (`_amount_rial_total`) نباید روی endpoint عمومی بروند.

### ۴.۵ کاردینالیتی و حریم خصوصی — قواعد سخت

- ❌ هرگز `UserId`, شماره تلفن، کد ملی، نام کارگاه/کارمند، عنوان پلن، `Guid`، مسیر واقعی درخواست (`/api/v1/employees/8f3…`) به‌عنوان برچسب.
- ✅ فقط enumهای کران‌دار: `Result.BadResultType`، `FormulaKey`، `PayrollRecordStatus`، ۶ قالب SMS، ۱۷ روت گروهی، کلاس وضعیت.
- ✅ `route` = قالب روت (`/api/v1/employees/{id}`)، نه URL؛ روت نامطابق → `"other"`.
- ✅ `source` لاگ کلاینت باید به whitelist نرمال شود (متن آزاد است و می‌تواند نام کاربر یا صفحه‌ی پویا داشته باشد).
- ✅ سقف تقریبی: امروز ۱۲ خانواده؛ پیشنهاد فاز ۱ حداکثر **~۶۰ خانواده / ~۱۵۰ سری** → حاشیه‌ی امن.

### ۴.۶ رشد داده و نگهداشت (عدد، نه حس)

| سناریو | سری در هر scrape | ردیف در روز (بازه‌ی ۶۰s) | تخمین حجم سالانه |
|---|---|---|---|
| امروز | ~۲۰ | ~۲۹ هزار | ~۳.۵ GB |
| + فاز ۱ (رخدادها، روت‌ها) | ~۱۵۰ | ~۲۱۶ هزار | ~۲۵ GB ⚠ |
| فاز ۱ + KPI با بازه‌ی ۳۰۰s | ~۱۵۰ (+۳۰ در بازه‌ی ۵ دقیقه) | ~۲۲۴ هزار | ~۲۶ GB ⚠ |

(هر ردیف با دو ایندکس تقریباً ۳۰۰–۴۰۰ بایت اشغال می‌کند.) این یعنی بدون نگهداشت، `MetricSamples` در یک سال به ده‌ها گیگ می‌رسد — و اگر دیتابیس روی **SQL Server Express** (سقف ۱۰GB) باشد، سیستم متوقف می‌شود. پیشنهاد:

1. یک probe/کوئری پاک‌سازی: `DELETE TOP (…) FROM dbo.MetricSamples WHERE CollectedAtUtc < DATEADD(day, -90, SYSUTCDATETIME())` در دسته‌های کوچک (ایندکس روی `CollectedAtUtc` موجود است ✅) — و همین برای `HealthChecks`؛
2. بازه‌ی probe متریک‌های پرحجم را ۶۰s → ۳۰۰s یا افزایش بازه‌ی KPI؛
3. برای داده‌ی تاریخی، rollup روزانه (میانگین/بیشینه در `MetricSamplesDaily`) و پاک‌سازی ردیف‌های خام قدیمی؛
4. histogram با bucketهای محدود (مثلاً ۱۰ bucket) فقط برای یک-دو عملیات کلیدی، نه همه.

### ۴.۷ سازگاری با تست و verification

- رندرِ متریک‌ها امروز تست دارد (`MetricsCollectorTests`)؛ خانواده‌های جدید هم باید همان الگو را داشته باشند (هر متریک یک assertion).
- `MetricsEndpointTests` فهرست `# TYPE`ها را چک می‌کند؛ افزودن خانواده‌ها آنجا مستند می‌شود.
- برای داشبورد: همان روشی که در این پروژه جواب داد — تولید JSON با اسکریپت + verifier که کوئری‌ها را با `sqlglot` روی schema واقعی resolve می‌کند، به‌جای ویرایش دستی.

---

## ۵. فازبندی پیشنهادی

### فاز ۱ — «شکاف‌ها را ببند» (۱۶ متریک، بیشترین ارزش/کمترین ریسک، بدون تغییر schema)

| # | متریک | چرا اول |
|---|---|---|
| ۱ | `MetricsBehavior` روی MediatR: `..._business_requests_total{request,result}` + `..._request_duration_seconds{request}` | با یک کلاس، همه‌ی شکست‌های HTTP-200 و مدت هر use case دیده می‌شود |
| ۲ | `wagecore_http_route_requests_total` + `_duration_seconds` + `wagecore_http_status_total` | پاسخ به «کدام endpoint؟» |
| ۳ | `wagecore_requests_blocked_total{gate}` | علت واقعی بسته‌شدن کاربران |
| ۴ | OTP: requests/verifications/resends + registrations + profile\_completions | ستون فقرات قیف |
| ۵ | پرداخت‌ها: submitted / decisions / issued / days\_granted | قیف درآمد |
| ۶ | حقوق: calculations{result} + calculation\_duration + transitions + imports{result} + import\_rows{result} | حجم واقعی کار |
| ۷ | SMS: sends{template,result} | ورود کاربر به پیامک وابسته است |
| ۸ | `wagecore_db_commands_by_source_total` + `db_slow_commands_total` | تفکیک کندی خواندن/نوشتن |

**معیار پذیرش فاز ۱:** `/metrics` خانواده‌های جدید را برمی‌گرداند؛ هر متریک تست رندر دارد؛ یک تست integration حضورشان را روی endpoint تأیید می‌کند؛ مانیتور بدون تغییر پارسر آن‌ها را در `MetricSamples` ذخیره می‌کند؛ داشبورد یکی-دو پنل جدید (قیف و صدور) می‌گیرد.

### فاز ۲ — «وضعیت و ظرفیت»

gaugeهای منابع (`process_*`, `gc_*`, `thread_pool_*`)، KPIهای وضعیت از مسیر B (اشتراک فعال، صف پرداخت، پوشش فیش)، لاگ کلاینت، پیامک‌های ردشده، تخفیف‌ها و بیانیه‌های پیمان، یک داشبورد «کسب‌وکار» جدا و هشدارها.

### فاز ۳ — «درست‌بودن و پایداری داده»

شمارنده‌های سلامت محاسبه (فرمول گمشده، خالص منفی، خارج از بازه‌ی تقویم)، نگهداشت/rollup، توکن روی `/metrics` (اگر فاز ۱ نکرده باشد)، و افزودن ستون‌های زمانی برای KPIهای زمان‌محور (تصمیم دامنه‌ای).

---

## ۶. پنل‌ها و هشدارهای پیشنهادی

**داشبورد کسب‌وکار (جدید، جدا از داشبورد فنی):**

| پنل | از کدام متریک |
|---|---|
| قیف امروز: کد درخواست‌شده → تأییدشده → ثبت‌نام → پروفایل کامل | `otp_*`, `registrations`, `profile_completions` |
| حجم درآمد ماهانه (تومان/ریال) | `subscription_payment_amount_rial_total`, `payroll_net_amount_rial_total` |
| صف بررسی پرداخت (تعداد و سن قدیمی‌ترین) | `kpi_pending_payments`, `kpi_oldest_pending_payment_hours` |
| فضای کاری فعال در ۷ روز | `kpi_active_workspaces_7d` (نیازمند تصمیم ۳) |
| فیش‌های این دوره به تفکیک وضعیت + پوشش کارکنان | `kpi_payslips_current_period`, `kpi_eligible_employees_without_payslip` |
| سلامت محاسبه: نرخ خطای فرمول/قانون | `payroll_formula_evaluations_total`, `payroll_law_data_missing_total` |
| نرخ موفقیت SMS به تفکیک قالب | `sms_sends_total` |
| خطاهای کلاینت به تفکیک صفحه | `client_logs_total` |

**هشدارهای پیشنهادی (به‌شکل کوئری SQL روی `MetricSamples`، همان الگوی فعلی README):**

| هشدار | شرط |
|---|---|
| شکست پیامک کد ورود | هر `rate(wagecore_sms_sends_total{template="verification_code",result="failed"}) > 0` در ۱۰ دقیقه |
| رشد خطای کسب‌وکاری | `wagecore_business_requests_total{result!="ok"}` ÷ کل > ۵٪ در ۳۰ دقیقه |
| شکست محاسبه‌ی حقوق | `wagecore_payroll_calculations_total{result="failed"} > 0` در یک دوره |
| فرمول/قانون گمشده | `wagecore_payroll_law_data_missing_total` صعودی |
| فیش خالص منفی | `wagecore_payroll_negative_net_total` صعودی (هر مقدار > ۰) |
| صف پرداخت گیرکرده | `kpi_oldest_pending_payment_hours > 24` |
| کاربر جدید صفر | `increase(wagecore_user_registrations_total[24h]) == 0` و ترافیک سالم |
| فشار ظرفیت | `wagecore_process_working_set_bytes` > ۱.۵GB یا `thread_pool_queue_length > 50` |
| کندی دیتابیس | `wagecore_db_slow_commands_total` صعودی در ۱۵ دقیقه |

---

## ۷. ریسک‌ها و موانع

| ریسک | توضیح | کاهش |
|---|---|---|
| افشای اطلاعات کسب‌وکاری | `/metrics` بی‌نام است | توکن (۴.۴) یا انتقال KPIهای حساس به مسیر B |
| کاردینالیتی انفجاری | یک برچسب اشتباه (UserId/تلفن) جدول را منفجر می‌کند | قواعد ۴.۵ + بازبینی هر برچسب جدید در PR |
| رشد بی‌پایان `MetricSamples` | امروز هیچ نگهداشتی نیست | بخش ۴.۶ پیش از افزودن ۱۵۰ سری |
| شکنندگی probe کوپل‌شده به SQL | تغییر نام ستون دامنه = KPI خراب | فایل کوئری متمرکز + تست `INFORMATION_SCHEMA` + health خودِ probe |
| ریست شمارنده‌ها با ری‌استارت | در بازه‌های بلند نمودارهای `rate` پرش می‌کنند | همین حالا در داشبورد مدیریت شده؛ KPIهای وضعیت را gauge نگه داریم |
| نبود ستون زمانی روی موجودیت‌ها | خیلی از KPIهای زمان‌محور (durée، aging، فعال بودن) غیرممکن‌اند | تصمیم ۳ |
| هزینه‌ی تست | هر متریک جدید = یک تست + یک خط در تست integration | الگوی موجود، ارزان |

---

## ۸. تصمیم‌هایی که باید گرفته شود

1. **فاز ۱ را شروع کنیم؟** (۱۶ متریک، بدون تغییر schema، بدون وابستگی جدید)
2. **امنیت `/metrics`:** توکن مشترک بگذاریم (پیشنهاد) یا بی‌نام بماند و متریک‌های پولی/کسب‌وکاری را به مسیر SQL ببریم؟
3. **KPIهای زمان‌محور:** ستون‌های زمانی (`CreatedAtUtc`/`UpdatedAtUtc`/`PaidAtUtc`) روی موجودیت‌های کسب‌وکاری اضافه شود؟ (بدون آن، «چقدر طول کشید»، «آخرین فعالیت» و «فضای کاری فعال» تا ابد غیرقابل‌محاسبه‌اند)
4. **نگهداشت داده‌ی متریک:** سیاست پیشنهادی (۹۰ روز خام + rollup روزانه) تأییدش می‌شود یا بازه‌ی دیگری می‌خواهید؟
5. **مسیر B:** به دیتابیس اپ از مانیتور وصل شویم (لاگین فقط‌خواندنی) یا KPIها را با شمارنده‌ی مسیر A بسازیم؟

---

## ۹. پیوست الف: نمونه‌ی پیاده‌سازی (پیش‌نویس تاریخی — با «پیوست ب» در پایان سند جایگزین شد)

```csharp
// Shared.Kernel/Abstractions/IBusinessMetricsRecorder.cs
public interface IBusinessMetricsRecorder
{
    void RecordOperation(string operation, string result);
    void RecordAmount(string kind, decimal amountRial);
    void RecordDuration(string operation, TimeSpan duration);
}
```

```csharp
// Shared.Application/Behaviors/MetricsBehavior.cs  (کنار ValidationBehavior موجود)
public sealed class MetricsBehavior<TRequest, TResponse>(IBusinessMetricsRecorder metrics)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    private static readonly string Operation = typeof(TRequest).Name.Replace("Command", "").Replace("Query", "");

    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var response = await next();
        metrics.RecordDuration(Operation, Stopwatch.GetElapsedTime(startedAt));

        // همان روش ValidationBehavior: TResponse یک Result<> عمومی است و با بازتاب خوانده می‌شود
        var kind = "ok";
        var type = typeof(TResponse);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Result<>))
        {
            var badType = type.GetProperty(nameof(Result<object>.BadResultType))!.GetValue(response);
            kind = badType?.ToString() ?? "ok";      // Validation | NotFound | General | Unauthorized
        }
        metrics.RecordOperation(Operation, kind);
        return response;
    }
}
```

```text
# /metrics — نمونه‌ی خروجی پس از فاز ۱
# HELP wagecore_otp_verifications_total OTP verifications by result.
# TYPE wagecore_otp_verifications_total counter
wagecore_otp_verifications_total{result="success",new_user="true"} 182
wagecore_otp_verifications_total{result="wrong_code",new_user="false"} 41
# TYPE wagecore_payroll_calculations_total counter
wagecore_payroll_calculations_total{result="issued"} 902
wagecore_payroll_calculations_total{result="failed"} 3
# TYPE wagecore_http_route_requests_total counter
wagecore_http_route_requests_total{route="/api/v1/payroll-records",method="POST",status_class="2xx"} 512
```

---

## ۱۰. جایی که این سند در آینده باید به‌روز شود

- `src/Web.Monitoring/README.md` — فهرست probe‌ها (اگر probe چهارم اضافه شد) و بازه‌ها؛
- `src/Web.Monitoring/grafana/README.md` — پنل‌ها و هشدارهای داشبورد؛
- `Solution Items/Ai/rules/persistence-and-operations.md` — پاراگراف مربوط به `Web.Monitoring`؛
- `Solution Items/Ai/rules/current-state.md` — اگر تصمیم ۳ (ستون‌های زمانی) اجرا شود.

---

## پیوست ب — فاز ۱ که پیاده شد (۲۰۲۶-۱۰-۱۳)

این پیوست جای پیوست «الف» (نمونه‌ی پیش‌نویس) را می‌گیرد: آنچه ساخته شد، نام‌های نهایی، و
تفاوت‌هایی که در پیاده‌سازی با پیش‌نویس پیدا شد.

### ب.۱ خانواده‌های نهایی روی `/metrics`

| خانواده | برچسب‌ها | معنی |
|---|---|---|
| `wagecore_http_route_requests_total` | `route`, `method`, `status` | درخواست به تفکیک **قالب route** (نه url واقعی)، متد و کلاس وضعیت |
| `wagecore_http_route_duration_seconds_{sum,count,max}` | `route`, `method` | تأخیر هر endpoint |
| `wagecore_http_status_total` | `status` | کد وضعیت دقیق (۲۰۰، ۴۰۳، ۴۲۹، …) |
| `wagecore_requests_blocked_total` | `gate` | درخواستی که فیلتر پروفایل/اشتراک رد کرد |
| `wagecore_db_commands_by_source_total` | `source`, `result` | دستورهای EF در برابر Dapper، و نتیجه |
| `wagecore_db_slow_commands_total` | `source` | دستور کندتر از آستانه |
| `wagecore_business_operations_total` | `operation`, `result` | نتیجه‌ی هر عملیات کسب‌وکاری (شامل ۱۰۶ use case) |
| `wagecore_business_events_total` | `event` | رخداد شمارشی، با وزن اختیاری (روزها، ردیف‌ها) |
| `wagecore_business_amount_rial_total` | `kind` | مبلغ ریالی (فروش اشتراک، خالص پرداختی) |
| `wagecore_business_operation_duration_seconds_{sum,count,max}` | `operation` | مدت هر عملیات کسب‌وکاری |

واژگان `operation`/`result`/`event`/`kind` که امروز واقعاً تولید می‌شوند:

* `otp.request{issued,reused,throttled,failed}`، `otp.resend{issued,too_soon,throttled,failed}`،
  `otp.verify{success,expired,wrong_code,attempts_exceeded}`؛
* رخدادهای `user.registered`، `user.logged_in`، `profile.completed`؛
* `subscription.payment_submitted{free_grant,offline_receipt}`،
  `subscription.payment_decided{approved,rejected}`، `subscription.issued{paid,free_grant}`؛
* `subscription.review` (مدت)، `subscription.days_granted` (وزنی)،
  `subscription.paid` و `subscription.payment_due` (ریالی)؛
* `payroll.issue{issued,updated,failed}`، `payroll.import{committed,rejected}`،
  `payroll.record_approved|record_paid|record_reverted` (رخداد وزنی)،
  `payroll.calculate` و `payroll.import` (مدت)، `payroll.issued_net` و `payroll.paid_net` (ریالی)،
  `payroll.import_rows_ok|import_rows_failed` (وزنی)؛
* `sms.<template>{sent,failed}` برای شش قالب پیامک؛
* نام هر فرمان/کوئری MediatR با نتیجه‌ی `ok|validation|notfound|general|unauthorized|exception`.

### ب.۲ کجا ثبت می‌شود

| لایه | چه چیزی |
|---|---|
| `Shared.Kernel/Abstractions` | `IBusinessMetricsRecorder` (سه ضمیمه: عملیات/رخداد، مبلغ، مدت)، `DatabaseSources`، `BusinessGates`؛ پیاده‌سازی no-op به نام `NullBusinessMetricsRecorder` |
| `Shared.Web/Extensions/Metrics` | `MetricsCollector` (سه رابط را پیاده می‌کند و همان یک نمونه است)، `HttpMetricsMiddleware`، `MetricsOptions` (توکن)، `MetricsConfigurationExtension` |
| `Shared.Application/Behaviors` | `MetricsBehavior` — یک کلاس برای همه‌ی ۱۰۶ درخواست MediatR |
| `Application` | قلاب‌های دامنه در هندلرها و سرویس‌ها (`Features/Users`, `Features/Subscriptions`, `Features/PayrollRecords`, `Services/Payroll`, `Services/Subscriptions`) |
| `Infrastructure` | `DatabaseMetricsInterceptor` (EF) و `ObservableDbCommand` (Dapper) با `source`؛ `MetricsSmsService` به‌عنوان decorator روی فرستنده‌ی پیامک |
| `Web.Api` | فیلترهای گیت (`RequireCompleteProfileFilter`, `RequireActiveSubscriptionFilter`)، سیم‌کشی در `Program.cs`، کلید `Metrics:Token` |

### ب.۳ سه تصمیمی که در پیاده‌سازی گرفته شد

1. **ترتیب `MetricsBehavior` حیاتی است.** باید **قبل از** `ValidationBehavior` ثبت شود: رفتارها
   از بیرون به داخل اجرا می‌شوند و validation با برنگرداندن نتیجه، زنجیره را قطع می‌کند؛ اگر
   MetricsBehavior بعد از آن باشد، بیشترین بخش شکست‌ها را نمی‌بیند.
2. **`NullBusinessMetricsRecorder` به‌جای شکستن میزبان‌ها.** Application خودش ثبت پیش‌فرض no-op
   را انجام می‌دهد، پس هر میزبانی که نقطه‌ی `/metrics` را سیم نکند هم کامپایل و اجرا می‌شود.
3. **توکن‌دار/بی‌توکن.** توکن خالی یعنی endpoint باز (توسعه و تست)، مقداردار یعنی `401` بدون
   هدر `X-Metrics-Token`. `/health` بی‌نام می‌ماند.

### ب.۴ تفاوت با پیش‌نویس پیوست الف

* برچسب کلاس وضعیت در خانواده‌ی route نامش `status` است (نه `status_class`) و کد عددی دقیق
  جداگانه در `wagecore_http_status_total{status}` می‌آید: نگه‌داشتن کد عددی روی route
  کاردینالیتی را چند برابر می‌کرد.
* به‌جای یک شمارنده‌ی اختصاصی برای هر use case، یک خانواده‌ی عمومی
  `wagecore_business_operations_total{operation,result}` ساخته شد؛ `MetricsBehavior` همه‌ی
  درخواست‌ها را با نام نوع فرمان/کوئری (بدون پسوند `Command`/`Query`) در آن می‌ریزد.
* هیستوگرام ساخته نشد: خلاصه (`_sum`/`_count`) به‌همراه `_max` همان کاری را می‌کند که داشبورد
  لازم دارد و پارسر مانیتور هم بدون تغییر آن را می‌خواند؛ سطل‌ها اگر لازم شد، فاز ۲.
* KPIهای وضعیت (مسیر B) و متریک‌های منابع (فاز ۲) دست نخوردند.

### ب.۵ داشبورد و مستندات

* داشبورد پنج ردیف جدید گرفت (۳۶ پنل): «sign-up and sign-in»، «payments, subscriptions and
  revenue»، «payroll work»، «Where the work goes»، «Business debugging». پنل‌های «(range)» خودشان
  ۳۰ روز را pin می‌کنند.
* پنل‌های جدید **تولیدشده**اند: `grafana/tools/build-dashboard-panels.py` مالک هر پنل با id
  بزرگ‌تر از ۱۰۰ است و `grafana/tools/verify-dashboard.py` همه‌ی کوئری‌ها (و کوئری‌های هشدار در
  `grafana/README.md`) را به‌عنوان T-SQL تجزیه می‌کند و نام خانواده/برچسب‌های ناموجود را رد می‌کند.
* `grafana/README.md` بخش پنل‌ها، قواعد خواندن و شش هشدار کسب‌وکاری جدید گرفت؛
  `src/Web.Monitoring/README.md` کلید `Token` و هشدار ۴۰۱ را گرفت؛ سه فایل از
  `Solution Items/Ai/rules` به‌روز شدند.

### ب.۶ وضعیت تأیید (چیزی که هنوز باید اجرا شود)

در محیط این تغییر `dotnet`، SQL Server، Docker و Grafana نبود. یعنی:

* همه‌ی فایل‌های C# فقط **از نظر نحوی** (parser) بررسی شده‌اند؛ **کامپایل نشده‌اند**.
* تست‌های جدید (رندر هر خانواده در `tests/Shared.Web.Tests /Metrics/MetricsCollectorTests.cs`،
  حضور خانواده‌ها روی endpoint و رفتار ۴۰۱/۲۰۰ در `tests/Integration.Tests/Api/MetricsEndpointTests.cs`،
  رفتار `MetricsBehavior` در `tests/Application.Tests/Behaviors/`) نوشته و بازبینی شده‌اند ولی
  اجرا نشده‌اند.
* داشبورد با اسکریپت verifier (شامل تجزیه‌ی T-SQL) بررسی شده، اما روی Grafana واقعی باز نشده است.

پیش از merge، روی ماشینی که SDK دارد:

```bash
dotnet build WageCore.slnx -c Release
dotnet test WageCore.slnx -c Release
```
