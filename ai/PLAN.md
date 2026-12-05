# PLAN — بازنویسی Web.Monitoring

> **تاریخ:** 2026-12-03 · **وضعیت:** پیش‌نویس برای تایید · **نویسنده:** Agent Mode
> **مبنای تصمیم‌ها:** review اولیه مخزن، لاگ‌های production (خطای ۱۱۰۱)، کالبدشکافی DLL نسخه deploy‌شده (compaction)، پاسخ‌های صاحب پروژه درباره host، چندپروژه‌ای و تنظیمات.

---

## ۱. چرا بازنویسی (نه ترمیم)

| مشکل وضعیت فعلی | شاهد |
|---|---|
| سورس compaction گم شده؛ فقط DLL مانده | `MonitoringRepository.cs` فعلی ۱۹۲ خط است ولی stack-trace لاگ به خط ۲۳۹ اشاره دارد |
| منطق compaction معیوب: **یک تراکنش غول‌پیکر** روزی یک‌بار، کلید خوردن به **خطای ۱۱۰۵** درحالی‌که خطای واقعی production **۱۱۰۱** است، بدون shrink، `AVG(Value)` روی شمارنده‌ها، rollup در **همان جدول** با پرچم `IsCompacted` | استخراج از رشته‌های DLL نسخه deploy |
| دیتابیس ۱ گیگی پر شده؛ probe متریک هر ۶۰ ثانیه شکست خورده؛ `/health` روی ۵۰۳ | لاگ‌های production |
| تنظیمات استاتیک (restart برای هر تغییر)، تک‌پروژه، بدون پنل، بدون تست، بدون درک ظرفیت | review |
| `TargetFramework` در csproj نیست → پروژه standalone build نمی‌شود؛ `.gitignore` نیست؛ `grafana/.env` با پسورد commit شده | review |

تصمیم صاحب پروژه: **سورس قدیمی chase نشود؛ از صفر، بهتر نوشته شود.**

---

## ۲. اصول طراحی (مستقیماً از گفته‌های صاحب پروژه)

1. **Portable بین همه hostها** — کد یکی است؛ روی IIS اشتراکی ویندوزی، Linux، یا container بدون تغییر اجرا می‌شود. بدون وابستگی به SQL Server Agent، بدون فایل‌قفل، بدون پیش‌فرض‌های مسیر.
2. **بهینه** — دیدگاه بهینه‌سازی در بخش ۱۱ آمده و در هر فاز اعمال می‌شود.
3. **ظرفیت = بودجه‌ی زنده** — هیچ عددی مثل «۱ گیگ» hard-code نمی‌شود. مانیتور فضای واقعی DB را می‌سنجد و سیاست‌ها را حول آن تنظیم می‌کند. فردا ۱۰ گیگ بدهد بازتر می‌گیرد، ۵۰۰ مگ شود فشرده‌تر نگه می‌دارد.
4. **تنظیمات داینامیک** — عمده تنظیمات از DB خوانده و بدون restart اعمال می‌شود؛ پنل ادمین با رمز برای تغییر همه‌چیز.
5. **هر پروژه = یک دیتابیس جدا** — ایزولاسیون کامل داده؛ پر شدن DB یک پروژه هرگز روی بقیه اثر ندارد. (اتصال به دیتابیس اپ‌ها لازم نیست — همان‌طور که تأیید شد.)
6. **نشکنه** — هیچ خطایی (probe، DB، config بد) میزبان را زمین نمی‌زند؛ خودترمیمی درون‌برنامه‌ای + قابل restart توسط هر نظارتی بیرون آن.
7. **سادگی** — وابستگی runtime فقط `Microsoft.Data.SqlClient`. رمز پنل طبق نظر صاحب پروژه در appsettings است (ولی hash می‌شود — صفر هزینه، صفر ریسک).

---

## ۳. معماری کلان

```
                        ┌───────────────────────────────────────────────┐
                        │              Web.Monitoring (یک پروسه)          │
                        │                                               │
 appsettings.json  ───► │  Bootstrap: رمز پنل + connection استور config   │
 (فقط bootstrap)        │                                               │
                        │  ┌─────────────┐   ┌──────────────────────┐   │
 Config DB  ◄──────────►│  │ Config Store │──►│ Probe Engine          │   │
 (Projects, Targets,    │  │ + hot reload │   │ (per project/target:  │   │
  Probes, Policies,     │  └─────────────┘   │  health + metrics)    │   │
  Settings, Log)        │                     └──────────┬───────────┘   │
                        │                                │ writes        │
                        │  ┌─────────────┐   ┌──────────▼───────────┐   │
 Admin Panel   ◄───────►│  │ Capacity     │──►│ Storage (per project  │   │
 (wwwroot + API)        │  │ Engine       │   │ DB: MetricSamples,    │   │
                        │  │ (budget,     │   │ HealthChecks,         │   │
                        │  │  ladder)     │   │ MetricRollups,        │   │
                        │  └──────┬──────┘   │ HealthRollups         │   │
                        │         │ triggers │                       │   │
                        │  ┌──────▼──────┐   └──────────────────────┘   │
                        │  │ Compaction  │                              │
                        │  │ Engine v2   │   /health  ◄── self-health   │
                        │  └─────────────┘                              │
                        └───────────────────────────────────────────────┘
```

**اجزای جدید/بازنویسی‌شده:**

| جزء | مسئولیت | وضعیت نسبت به کد فعلی |
|---|---|---|
| `ConfigStore` | خواندن/نوشتن تنظیمات از DB + hot-reload + last-known-good | جدید |
| `ProjectRegistry` | فهرست پروژه‌ها؛ به‌ازای هر پروژه یک موتور probe و یک DB | جدید (تعمیم HealthTargets فعلی) |
| `Probe Engine` | حلقه‌های probe با timeout سخت، watchdog و backoff | بازنویسی از `MonitoredBackgroundService` (الگوی ایزولاسیون حفظ می‌شود) |
| `Capacity Engine` | سنجش فضای DBها، محاسبه بودجه، نردبان اضطراری | جدید |
| `Compaction Engine v2` | rollup دسته‌ای + حذف دسته‌ای + زمان‌بندی چندباره/رویدادی | جایگزین `DataCompactionService` گمشده |
| `Retention Policy Engine` | قواعد لایه‌ای per متریک، مشتق از بودجه ظرفیت | جدید |
| `Admin Panel` | UI استاتیک + minimal API + احراز ورود | جدید |
| `PrometheusTextParser` | پارسر Exposition | **حفظ می‌شود** (باکیفیت است) + تست اضافه می‌شود |
| `/health` | گزارش زنده + ظرفیت + وضعیت compaction | گسترش می‌یابد |

---

## ۴. مدل داده

### ۴.۱ Config DB (یک دیتابیس کوچک؛ ثبت‌نام پروژه‌ها و تنظیمات)

> تصمیم باز (بخش ۱۴): دیتابیس اختصاصی config یا یکی از DB پروژه‌ها. پیشنهاد: اختصاصی (روی همان سرور databaseasp.net) تا پر شدن DB پروژه‌ای هرگز config را نبلعد.

| جدول | ستون‌های کلید | محتوا |
|---|---|---|
| `Projects` | `Id, Name, ConnectionString, Enabled, CreatedUtc, UpdatedUtc` | هر پروژه با DB مخصوص خودش |
| `ProbeTargets` | `Id, ProjectId, Kind(Health/Metrics), Name, Url, Token, Enabled, IntervalSeconds, InitialDelaySeconds` | targetهای سلامت و متریک |
| `RetentionPolicies` | `Id, ProjectId, Pattern, RawRetentionMinutes, Levels(json: [{bucketMinutes, retentionDays}], Agg)` | قواعد لایه‌ای per الگوی متریک |
| `Settings` | `Key, Value` | ساعت‌های compaction، آستانه‌های بودجه، تنظیمات پنل و… |
| `CompactionRuns` | `Id, ProjectId, StartedUtc, FinishedUtc, Status, RawDeleted, RollupInserted, Error, Trigger(Schedule/Size/Manual)` | تاریخچه اجرا برای پنل و عیب‌یابی |

### ۴.۲ DB هر پروژه (داده — سازگار با عقب)

| جدول | تغییر |
|---|---|
| `MetricSamples` | **بدون تغییر schema** (ستون `IsCompacted` موجود اگر هست، نادیده گرفته می‌شود) |
| `HealthChecks` | **بدون تغییر schema** — پنل‌های Grafana فعلی تا فاز ۵ سالم می‌مانند |
| `MetricRollups` (جدید) | `BucketStartUtc, BucketMinutes, MetricName, Labels, ValueFirst, ValueLast, ValueAvg, ValueMin, ValueMax, SampleCount` — تجمیع **درست** per نوع: برای counter `Last−First` یعنی delta واقعی سطل؛ برای gauge میانگین/کمینه/بیشینه. دیگر `AVG` روی شمارنده خبر نمی‌کند |
| `HealthRollups` (جدید) | `BucketStartUtc, Target, LastStatus, LastHttpStatusCode, AvgDurationMs, MaxDurationMs, HealthyCount, UnhealthyCount, SampleCount` |

**چرا rollup در جدول جدا (نه `IsCompacted` مثل قبل):** جدول خام دست‌نخورده می‌ماند → کوئری‌های داشبورد فعلی تا فاز ۵ نشکنند؛ اشتباه TakingAVG-on-counters دیگر ممکن نیست؛ پاک‌سازی rollupها مستقل از خام است.

---

## ۵. موتور ظرفیت (Capacity Engine)

هر `CapacityPollMinutes` (پیش‌فرض ۵) برای هر پروژه DB:

```sql
SELECT SUM(CASE WHEN type = 0 THEN size ELSE 0 END) * 8 / 1024.0 AS data_mb,   -- ROWS→MB
       MAX(CASE WHEN max_size = -1 THEN 2097152 ELSE max_size END) * 8 / 1024.0 AS max_mb
FROM sys.database_files;
-- به‌علاوه فضای استفاده‌شده واقعی از sys.allocation_units ( Reserved )
```

- **بودجه مؤثر** = `min(max_mb, سقف پلن اگر اعلام شد) × BudgetTargetPercent` (پیش‌فرض ۷۵٪).
- **نسبت اشغال** = `used_mb / budget_effective`.
- **نردبان اضطراری** (per پروژه، مستقل از بقیه):

| نسبت | اقدام |
|---|---|
| < ۷۵٪ | عادی — compaction طبق schedule |
| ≥ ۷۵٪ | compaction زودتر از موعد + لاگ INFO |
| ≥ ۸۵٪ | حذف دسته‌ای rawهای کم‌اولویت (levelهای بلندتر زودتر بسوزند) + pause موقت scrapeهای سنگین |
| ≥ ۹۳٪ | فقط نوشتن HealthChecks خام؛ MetricSamples موقتاً با backoff بلند |
| ≥ ۹۷٪ | emergency purge دسته‌ای قدیمی‌ترین rawها تا رسیدن زیر آستانه — **با پشتیبانی از هر سه خطای ۱۱۰۱ / ۱۱۰۵ / ۹۰۰۲** (درسِ باگ نسخه قبل) |

- وضعیت ظرفیت در `/health` و پنل نمایش داده می‌شود؛ `SelfHealth` مثل قبل هر ۶۰ ثانیه می‌زند (گرم نگه داشتن app روی hostهای اشتراکی با idle-timeout).

---

## ۶. سیاست نگهداشت لایه‌ای (Retention Policy Engine)

قاعده = «الگو → زنجیره لایه‌ها». نمونه (پیش‌فرض‌های اولیه؛ همه از پنل قابل تغییر):

| الگو | raw | لایه‌ها |
|---|---|---|
| `*_in_flight`, `*_uptime_seconds`, `*_process_*` (پرنوسان/لحظه‌ای) | ۱ ساعت | `60m:2d` |
| `*_business_*`, `*_otp_*`, `*_subscription_*` (شمارنده‌های مهم کسب‌وکار) | ۲ روز | `5m:14d`, `60m:90d`, `1440m:365d` |
| `*_http_route_*`, `*_db_*` | ۶ ساعت | `15m:7d`, `60m:60d` |
| بقیه (`*`) | ۲۴ ساعت | `60m:30d` |
| `HealthChecks` | ۴۸ ساعت | `60m:180d` |

**قواعد:**
- هر لایه = `BucketMinutes` × `RetentionDays`؛ raw قدیمی‌تر از `RawRetentionMinutes` به لایه اول می‌رود، لایه‌های قدیمی‌تر به بعدی (downsampling زنجیره‌ای).
- **بودجه‌پذیری:** اگر ظرفیت تنگ شد، موتور به‌ترتیب از لایه‌های بلندمدت کم می‌کند (کف: `MinimumRawMinutes` پیش‌فرض ۳۰ دقیقه — هیچ‌چیز زیر آن raw نمی‌سوزد مگر در emergency purge).
- `RetentionDays: 0` معنای «همین الان جمع کن» دارد (شفاف‌سازی رفتار مبهم نسخه قبل).

---

## ۷. Compaction Engine v2

**تریگرها (هر سه):**
1. **Schedule:** لیست ساعت‌های UTC (پیش‌فرض `[2, 8, 14, 20]` — یعنی ۴ بار در روز؛ قابل تنظیم از پنل، حتی هر چند ساعت).
2. **Event-driven:** هر poll (پیش‌فرض ۱۵ دقیقه) چک می‌کند «آیا ردیف خام قدیمی‌تر از cutoff هست؟» — اگر بله و فاصله از run قبلی > `MinCompactionIntervalMinutes`، اجرا می‌کند.
3. **Size-triggered:** از نردبان ظرفیت (بخش ۵).

**الگوریتم (خروج از دامِ تراکنش غول‌پیکر):**
```
حلقه:
  SELECT TOP (@ChunkRows) ... INTO #batch  از rawهای قدیمی‌تر از cutoff   (بدون ROWLOCK)
  اگر خالی: پایان
  BEGIN TRAN
     INSERT INTO MetricRollups SELECT aggregation FROM #batch GROUP BY bucket, name, labels
     DELETE TOP (@ChunkRows) از rawهای همان کلیدها
  COMMIT
  pace: WAITFOR/Task.Delay(@ChunkPauseMs)  بین batchها
```
- هر تراکنش = یک chunk (پیش‌فرض ۲۰٬۰۰۰ ردیف) → نه timeout ۳۰ ثانیه‌ای، نه lock escalation کُشنده، نه لاگ فشار.
- **Idempotent و قابل ادامه:** اگر بین chunkها کرش کند، از ادامه همان cutoff شروع می‌کند (chunkها بر پایه timestamp‌اند نه شمارنده).
- خطای فضا (۱۱۰۱/۱۱۰۵/۹۰۰۲) → رفتن به emergency purge بخش ۵ و retry با backoff.
- `ShrinkAfterCompaction` (پیش‌فرض **false**؛ روی hostهای اشتراکی شاید مجاز نباشد): اگر true بود، بعد از حذف عمده `DBCC SHRINKFILE` با try/catch که شکستش فقط warn می‌شود. **نکته‌ی کلیدی از تحلیل ما:** حذف به‌تنهایی فایل را جمع نمی‌کند؛ یا shrink باید Happ کند یا بودجه‌ی سیاست retention طوری تنظیم شود که به سقف نرسد — طراحی ما هر دو را دارد.
- هر run در `CompactionRuns` ثبت می‌شود (پنل می‌خواند).

---

## ۸. چندپروژه‌ای و hot-reload

- `ProjectRegistry` هر `ConfigPollSeconds` (پیش‌فرض ۳۰) نسخه config را چک می‌کند (یک کوئری `MAX(UpdatedUtc)` یا ستون `Version` در `Settings`)؛ در تغییر:
  - پروژه جدید → ساخت موتور probeهایش؛
  - حذف/غیرفعال → توقف نرم حلقه‌ها (حالا که run می‌کنند تمام شود)؛
  - تغییر فاصله/url/token → اعمال در run بعدی همان probe (options هر سیکل خوانده می‌شود، مثل `ProbeOptions` فعلی ولی از config store).
- **ایزولاسیون:** هر پروژه موتورهای خودش را دارد؛ DB خراب/کند یک پروژه فقط probeهای خودش را متأثر می‌کند (همان الگوی `MonitoredBackgroundService` فعلی که خوب بود).
- **Fallback:** اگر Config DB قاطع نباشد → با last-known-good در حافظه ادامه می‌دهد + خطای لاگ؛ در cold-start اگر config DB خالی/در دسترس نبود، **seed از appsettings** (مسیر مهاجرت از config فعلی).

---

## ۹. پنل ادمین

- **میزبانی:** صفحه یک **Razor Page** است (`Pages/Admin/Index.cshtml`) که با خودِ برنامه کامپایل می‌شود؛ assetها در `wwwroot/admin` و API دست‌نخورده زیر `/admin/api/*`. بدون buildchain JS (vanilla JS محلی)، بدون وابستگی جدید.
  - چرا Razor Page و نه رشته‌ی C#: صفحه‌ای که داخل کد باشد نه highlighter دارد نه رنگ‌خطا، و هر تغییرش یک build کامل از مانیتور می‌خواست. حالا `dotnet build` خودش صحت markup را می‌سنجد.
  - **عقده‌ای که باید دانست:** یک Razor Page هم مثل هر endpoint دیگری از طریق *application parts* کشف می‌شود و آن کشف از `IWebHostEnvironment.ApplicationName` یعنی نام assembly ورودی انجام می‌شود. به همین دلیل تستِ مسیرها باید assembly برنامه را صریح معرفی کند (`AddApplicationPart`) — وگرنه `/admin` در تست ۴۰۴ می‌دهد در حالی که در production کار می‌کند.
- **ورود:** `POST /admin/api/login` با رمز (از appsettings؛ **SHA256+salt hash** ذخیره می‌شود نه plain — همان سادگی، بدون هزینه) → cookie HttpOnly؛ rate-limit: ۵ خطا در ۵ دقیقه per IP (in-memory).
- **صفحه‌ها:**
  1. **داشبورد ظرفیت** — per پروژه: used/max/percent، نردبان، آخرین compaction
  2. **پروژه‌ها** — CRUD + connection string
  3. **Targetها** — health/metrics per پروژه (افزودن سایت = یک فرم، مثل خواسته «چند سایت»)
  4. **سیاست‌های نگهداشت** — قواعد لایه‌ای + اسلایدرها
  5. **تنظیمات** — ساعات compaction، آستانه‌ها، pollها
  6. **لاگ compaction** — از `CompactionRuns` + دکمه‌ی **Compact now** (دستی، per پروژه)
  7. **وضعیت probeها** — همان snapshot `/health` به‌صورت زنده
- `Admin:Enabled=false` کل پنل را خاموش می‌کند (فقط `/health` عمومی می‌ماند).

---

## ۱۰. مقاوم‌سازی و portability

**درون‌برنامه‌ای:**
- timeout سخت روی هر run probe و هر عملیات DB (`CancellationTokenSource` linked) → watchdog هیچ probe گیرکرده‌ای را رها نمی‌کند؛ run بیش‌ازحد طولانی کنسل و ثبت failure می‌شود.
- **backoff نمایی** برای خطاهای DB (۵s → ۱۰s → … → ۵m cap) به‌جای retry ثابت ۶۰ ثانیه‌ای روی دیوار ۱۱۰۱.
- اعتبارسنجی config قبل از اعمال؛ config بد = keep last-known-good + لاگ، نه crash.
- `BackgroundServiceExceptionBehavior.Ignore` + global exception handler روی endpointها.
- shutdown تمیز (حلقه‌ها با stoppingToken؛ نوشتن‌های in-flight با timeout کوتاه).

**سطح host (بدون ورود به جزئیات هیچ hostی):**
- appstatelessness: همه‌ی وضعیت پایدار در DB است؛ restart در هر لحظه بی‌ضرر است.
- خروجی‌ها: `web.config` برای IIS (publish استاندارد) و اجرای console برای Linux/container — **یک کد، دو میزبانی**.
- `/health` بدون احراز هویت با وضعیت ۲۰۰/۵۰۳ — هر uptime-monitor بیرونی بتواند زنده‌اش نگه دارد و در صورت نیاز host را restart کند.
- بدون SQL Agent، بدون Windows Service اجباری، بدون مسیر فایل hardcoded (لاگ‌ها فقط از طریق ILogger).

---

## ۱۱. چک‌لیست بهینه‌سازی («پروژه باید بهینه باشه»)

| بعد | اقدام |
|---|---|
| SQL | حذف hintهای `ROWLOCK` (سربار بدون فایده — escalation هر حال می‌افتد)؛ کوئری‌های sargable روی ایندکس‌های موجود؛ chunking با `TOP`؛ batch insert رولاپ‌ها؛ `SqlBulkCopy` برای خام (حفظ) |
| Round-trip | یک connection per عملیات + pooling پیش‌فرض؛ poll ظرفیت/config با کوئری سبک و ایندکس‌پسند |
| حافظه | snapshotهای immutable (الگوی فعلی حفظ)؛ پارسر streaming (حفظ)؛ هیچ cache نامحدودی |
| CPU | timer-driven؛ pace بین chunkها؛ self-health سبک |
| حجم داده | rollup ساعتی ≈ ۶۰× کاهش؛ payload در `HealthChecks` فقط وقتی نسبت به ردیف قبلی همان target **تغییر کرده** ذخیره شود (اختیاری، پیش‌فرض روشن) — timeline و «آخرین گزارش» داشبورد intact می‌مانند چون status per ردیف سر جایش است |
| ایندکس | `MetricRollups`: cluster `(BucketStartUtc)`؛ `HealthRollups`: `(Target, BucketStartUtc)` — برای کوئری‌های Grafana فاز ۵ |
| footprint | یک package خارجی: `Microsoft.Data.SqlClient` |

---

## ۱۲. فازها و معیار پذیرش

| فاز | محتوا | معیار پذیرش |
|---|---|---|
| **۰. بهداشت مخزن** ✅ | افزودن `TargetFramework=net8.0` به csproj؛ `.gitignore`؛ `git rm --cached grafana/.env`؛ اسکریپت `build.sh`/`build.ps1` | `dotnet build` روی ماشین صاحب پروژه سبز شود — **هنوز سبز نشده: در این محیط `dotnet` نصب نیست؛ باید روی ماشین شما اجرا شود** |
| **۱. موتور ذخیره‌سازی v2** (تک‌پروژه، config از appsettings) ✅ | Capacity Engine + Retention Policy + Compaction v2 + جداول rollup + `/health` گسترش‌یافته + **پروژه تست** (policy engine، پارسر، chunking) | با داده synthetic: رشد پایدار زیر بودجه؛ compaction چندباره در روز؛ تست‌ها سبز — **کامپایل و ۱۲۱ تست در CI سبز شد (ubuntu و windows)** |
| **۲. Config DB + چندپروژه** ✅ | جداول config، Registry، hot-reload، seed از appsettings، ایزولاسیون | **ساخته شد و در CI سبز:** SQLite در `App_Data/monitoring-config.db`، `ProjectRegistry`/`ProjectSupervisor`/`ProjectStorage`، هر پروژه DB جدا؛ تغییر فاصله‌ی probe در یک حلقه اعمال می‌شود بدون restart |
| **۳. پنل ادمین** ✅ | login+rate-limit، CRUD کامل، ظرفیت، Compact now | **ساخته شد:** `/admin` با رمز hash‌شده، rate-limit پنجره‌لغزان، CSRF، audit log، و Compact now. افزودن target از مرورگر و دیدنش در `/health` در حلقه‌ی بعدی probe (کمتر از یک اینتروال) |
| **۴. سخت‌سازی** ✅ | watchdog/backoff/global handlers، تست بار، مستندات | **ساخته شد:** `ProbeWatchdog` + `WatchdogService` (restart خودکار probe بی‌حرکت)، `ProbeBackoff` (پس‌روی نمایی تا سقف)، `HostResilience` (global exception handler)؛ هیچ مسیری host را نمی‌کُشد |
| **۵. Grafana** ✅ | پنل‌های rollup-aware، حذف وابستگی به IsCompacted، تولید با اسکریپت + verifier | **ساخته شد:** `grafana/dashboards/monitoring-rollup.json` فقط لایه‌های summarised و journal را می‌خواند؛ `grafana/tools/verify-dashboards.py` نام جدول، نام ستون، متغیر و رمز را چک می‌کند و در CI اجرا می‌شود |

**ترتیب تحویل:** فاز ۰+۱ با هم (هسته‌ی مشکل فعلی)، بعد ۲، بعد ۳، بعد ۴. فاز ۵ هر وقت شما گفتید.

### وضعیت فعلی (به‌روزرسانی ۱۴۰۴/۰۹/۱۲)

**فاز ۰ و ۱ تمام و *تأییدشده* هستند.** برخلاف دفعه‌ی قبل، این بار کامپایل و تست واقعاً انجام شد — از طریق GitHub Actions، چون در این محیط `dotnet` نصب نیست:

- هر push روی `.github/workflows/build.yml` را اجرا می‌کند: restore، build، **۱۲۱ مورد تست** و publish روی **ubuntu و windows**.
- آخرین وضعیت: **هر دو سبز**. یعنی پروژه کامپایل می‌شود، همه‌ی تست‌ها پاس می‌شوند و خروجی publish ساخته می‌شود.
- لاگِ runner از اینجا قابل خواندن نیست (از هاست blob سرو می‌شود)، برای همین `ai/tools/ci-diagnostics.sh` خطاهای کامپایل و تست را به **annotation** تبدیل می‌کند که از طریق API خوانده می‌شود. با همین، هفت خطای کامپایل و شش انتظارِ غلطِ تست پیدا و اصلاح شد.

**تغییرات مهم از آخرین گزارش:**

| مورد | تغییر |
|---|---|
| `RuntimeIdentifier` در csproj | حذف شد؛ حالا به commandِ publish منتقل شده (`-r win-x64 --self-contained false`). قبلاً پروژه‌ی تست نمی‌توانست به آن ارجاع بدهد. |
| `volatile DateTimeOffset?` | CS0677 — به ticks با `Volatile.Read/Write` تبدیل شد. |
| `SqlErrorCollection` | المان‌ها `object` هستند؛ حلقه‌ها الان `SqlError` را نام‌گذاری می‌کنند. |
| `MetricNameFilter` | پرانتزها بعد از کل زنجیره‌ی AND بسته می‌شوند و OR وقتی چند owner دارد گروه‌بندی می‌شود (بدون آن `AND` بیرونِ `WHERE` معنی را می‌شکند). |
| CA2017 | سه لاگ در `CapacityEngine` placeholder `{Max}` داشتند بدون آرگومان. |

**بهداشت مخزن (چون open-source می‌شود):**

- `grafana/.env` با رمز واقعی SQL Server **از کل تاریخچه‌ی این شاخه حذف شد** (`git filter-repo`)، به‌همراه `docs/` و هر اثری از پروژه‌های دیگر.
- `.gitignore`: `appsettings.*.json` (فقط `appsettings.json` ردیابی می‌شود)، `secrets.json`، `Properties/PublishProfiles/`، `*.pfx`.
- الگوهای retention حالا prefix-agnostic هستند (`*_business_*`)، یعنی هم با متریک‌های شما کار می‌کنند هم هیچ نامی از پروژه‌های دیگر باقی نمی‌گذارند.
- `Web.Monitoring/grafana/` و `Web.Monitoring/docs/` از گیت خارج شدند ولی **روی دیسک مانده‌اند** (ignore شده‌اند).

> ⚠️ **یک کار که فقط شما می‌توانید انجام دهید:** این مخزن **عمومی** است و رمز `sa` در `grafana/.env` (و در `appsettings.json` داخل `bin/` روی شاخه‌ی `deployed-snapshot`) **همین حالا هم عمومی است**. حذف از تاریخچه آن را برنمی‌گرداند — **همین امروز آن رمز را عوض کنید**. تاریخچه‌ی `main` و `deployed-snapshot` هنوز آلوده است و من اجازه‌ی push به آن شاخه‌ها را ندارم.

---

## ۱۵. چیزی که از قبل قطعی است (از تحلیل لاگ+DLL)

- ریشه پر شدن ۱ گیگ: ترکیب **رشد ~۲۰۰هزار ردیف/روز** + compaction **روزی یک‌بار با تراکنش غول‌پیکر و احتمالاً timeout/shکست‌دهنده** + **کلید ۱۱۰۵ به‌جای ۱۱۰۱** + **بدون shrink**. طراحی این plan هر چهار را جداگانه درمان می‌کند.
- `/health` فعلی ۵۰۳ چون api-metrics مدام می‌شکند — با backoff و emergency purge، این زنجیره شکست هم قطع می‌شود.
---

## ۱۶. فازهای ۲ تا ۵ — چه چیزی ساخته شد

### ۱۶.۱ Config DB (فاز ۲)

تنظیمات از `appsettings.json` به **SQLite** منتقل شد: `App_Data/monitoring-config.db` کنار خود برنامه.

- **جدول‌ها:** `ConfigRevision`، `Projects`، `HealthTargets`، `HostSettingsRow`، `AdminUsers`، `Secrets`، `AuditLog`.
- **seed یک‌باره:** اولین اجرا از `appsettings.json` پر می‌شود (`SeedAsync` با `IsEmptyAsync()` محافظت می‌شود)؛ از آن به بعد **SQLite منبع حقیقت است** و `appsettings.json` فقط bootstrap است.
- **hot-reload بدون restart:** هر probe و هر engine تنظیماتش را از registry در **حلقه‌ی بعدی** می‌خواند. `ProjectConfig.StorageFingerprint` (SHA256 روی نام، connection string، retention، storage، capacity، compaction) سیگنال restart است: فقط وقتی این عوض شود موتور ذخیره‌سازی یک پروژه از نو ساخته می‌شود، نه وقتی فاصله‌ی probe عوض می‌شود.
- **اگر SQLite نباشد:** برنامه سرِپا می‌ماند و از `appsettings.json` کار می‌کند (`Available` / `UnavailableReason`). یک فایل config خراب نباید کل مانیتورینگ را بخواباند.
- **هر پروژه یک دیتابیس جدا** با connection string، health targetها و probeهای خودش. `ProjectSupervisor` برای هر پروژه `ProjectStorage` (به‌همراه Capacity Engine و Compaction Engine خودش) می‌سازد.

> **قاعده‌ای که نقض نمی‌شود:** به دیتابیس خودِ برنامه‌های تحت پایش هرگز وصل نمی‌شویم. probeها فقط HTTP می‌زنند.

### ۱۶.۲ پنل ادمین (فاز ۳)

`/admin` — یک صفحه‌ی تک‌فایلی، بدون فریم‌ورک اضافی.

- **رمز hash شده:** PBKDF2 با salt و iterations اختصاصی برای هر کاربر. `Monitoring:Admin:Password` در `appsettings.json` *هاش می‌شود*؛ اگر نباشد، **یک‌بار** رمز تصادفی ساخته و **فقط در لاگ** نوشته می‌شود. هیچ رمزی commit نمی‌شود.
- **rate-limit:** پنجره‌لغزان روی آدرس، به‌همراه قفل موقت حساب بعد از شکست‌های پیاپی (`FailedAttempts` / `LockedUntilUtc`).
- **CSRF:** هر مسیر write توکن `X-Monitoring-Csrf` می‌خواهد. کوکی `HttpOnly` + `SameSite=Strict`، و `Secure` فقط روی https.
- **audit:** هر ورود، تغییر و compact در `AuditLog` ثبت می‌شود.
- **secrets ماسک می‌شوند:** `SecretScrubber` هر چیز شبیه رمز را در پاسخ‌ها جای `********` می‌گذارد؛ اگر خودِ ماسک را برگردانید یعنی «دست نزن».
- **CRUD کامل از مرورگر:** پروژه، target، retention، ظرفیت، و **Compact now** (که `MaintenanceCoordinator.RequestManualCompaction` را صدا می‌زند).

### ۱۶.۳ سخت‌سازی (فاز ۴)

- **`ProbeWatchdog`:** probeای که از بودجه‌ی زمانی‌اش بیشتر بی‌حرکت بماند، stale حساب می‌شود و `WatchdogService` آن را restart می‌کند. probeای که هیچ‌وقت اجرا نشده با `RegisteredAtUtc` سنجیده می‌شود، نه با صفر.
  - بودجه `interval × factor` (کف ۳۰ ثانیه) **نیست**؛ همان چیزی است که probe قول داده: همان عدد، یا انتظارِ بعد از آخرین خطا (`ProbeBackoff`)، یا `InitialDelay` — هرکدام بزرگ‌تر بود، به‌علاوه‌ی یک‌چهارمِ آن به‌عنوانِ فرصت.
  - دلیلش یک باگ واقعی بود: probeای که مدام می‌شکند طبق طراحی فاصله‌اش را زیاد می‌کند (تا ۱۵ دقیقه)، ولی بودجه فقط `interval × factor` بود — پس watchdog همان probe را restart می‌کرد که داشت استراحتش را تمام می‌کرد. و بدتر: `StopProbeAsync` probe را از state پاک می‌کند، شمارنده‌ی خطا هم پاک می‌شد، نردبان backoff از صفر شروع می‌شد و **تارگِی که خوابیده بود تا ابد با interval اصلی صدا زده می‌شد** — دقیقاً همان چیزی که backoff برای جلوگیری از آن ساخته شد.
  - probeای که واقعاً مرده همچنان پیدا می‌شود: گزارش‌دادنِ تلاش را متوقف می‌کند، پس سکوتش از قولِ خودش بزرگ‌تر می‌شود. بدترین حالت: سقفِ backoff + یک‌چهارمِ آن (حدود ۱۹ دقیقه).
- **`ProbeBackoff`:** پس‌روی نمایی با سقف (`MaximumExponent = 8`). probeای که مدام می‌شکند، به‌جای کوبیدن به هدف، فاصله‌اش را زیاد می‌کند — این همان چیزی است که زنجیره‌ی شکست `/health` را قطع می‌کند.
- **`HostResilience`:** global exception handler؛ هیچ استثنایی در یک حلقه‌ی پس‌زمینه host را نمی‌کُشد.
- **`MonitoredBackgroundService`:** probe غیرفعال یا بدون URL یک‌بار park می‌شود (نه در هر تکرار)، و `StopAsync` با grace token محدود می‌شود.

### ۱۶.۴ Grafana (فاز ۵)

`grafana/dashboards/monitoring-rollup.json` — **۱۲ پنل، همه rollup-aware.**

نکته‌ی طراحی: داشبورد **فقط** `MetricRollups` / `HealthRollups` / `MaintenanceRuns` را می‌خواند، نه جداول خام. این عمدی است — داشبوردی که روی ردیف خام کشیده شود یک هفته بی‌نقص به نظر می‌رسد و بعد که قواعد retention ردیف‌ها را پاک می‌کنند، **بی‌صدا** داده از دست می‌دهد. جداول خام هنوز سر جایشان هستند و DDLشان **بایت‌به‌بایت همان چیزی است که بوده**؛ داشبورد قدیمی هم کار می‌کند.

- هر پنل یک `description` دارد که می‌گوید برای چیست و چه چیزی باعث می‌شود دروغ بگوید.
- **یک datasource به‌ازای هر دیتابیس پروژه** (متغیر `DS`)، چون هر پروژه DB جدا دارد.
- `bucket` و `metric` از خود دیتابیس پر می‌شوند (`DISTINCT BucketMinutes`)، پس لیست هیچ‌وقت با داده نمی‌خواند.
- `docker-compose.yml` + `provisioning/` + `.env.example`. **رمز از environment می‌آید**، نه از فایلی که commit می‌شود.

### ۱۶.۵ دو باگ واقعی که تست‌ها پیدا کردند

| باگ | اثر | اصلاح |
|---|---|---|
| `ConfigStore.UpsertProjectAsync` health targetها را نمی‌نوشت | پروژه‌ای که از مرورگر ساخته می‌شد **هیچ targetی نداشت** و `/health` آن خالی می‌ماند — یعنی معیار پذیرش فاز ۳ نقض می‌شد | حالا هر targetی که پروژه با خود دارد نوشته می‌شود؛ targetهای غایب دست‌نخورده می‌مانند |
| `ProjectConfig.NameFromConnectionString` فقط `Database=` را می‌شناخت | connection string با `Initial Catalog=` (شکل متداول در ابزارهای مایکروسافت) نام پروژه را اشتباه استخراج می‌کرد | هر دو شکل پذیرفته می‌شود |

### ۱۶.۶ پنل ادمین: از رشته‌ی C# به Razor Page

صفحه دیگر یک رشته داخل کد نیست:

- `Pages/Admin/Index.cshtml` + `Pages/Shared/_AdminLayout.cshtml` + `Pages/Admin/IndexModel.cs`. هشت بخش، و ناوبری و عنوان‌ها از **یک لیست** ساخته می‌شوند (`IndexModel.Sections`) تا واژه‌ها دو جا نوشته نشوند.
- assetها: `wwwroot/admin/admin.css` و `wwwroot/admin/admin.js` — هر دو در گیت، و SDK پروژه‌ی وب خودشان را منتشر می‌کند.
- **بک‌اند دست‌نخورده:** `MapAdminPanel()` همان `/admin/api/*` است؛ فقط لایه‌ی نمایش جابه‌جا شد.
- `Admin/AdminPage.cs` که صفحه را رشته می‌ساخت حذف شد.
- در CI صفحه در jsdom رندر و کلیک می‌شود (`ai/tools/check-admin-page.mjs`)، چون یک خطای سینتکس در JS یک صفحه‌ی سفید می‌دهد در حالی که همه‌ی تست‌های .NET سبز هستند.

باگ‌هایی که در این مسیر پیدا و رفع شدند:

| باگ | اثر | رفع |
|---|---|---|
| `admin.js` در دو بخش نام‌های PascalCase می‌خواند ولی API camelCase می‌فرستاد | فیلدها خالی رندر می‌شدند و **ذخیره یک تنظیم سالم را با مقدار خالی بازنویسی می‌کرد** | نام‌ها اصلاح شد + چک رگرسیون در `check-admin-page.mjs` |
| `WriteAuditAsync(actor, action, null)` | ستون NOT NULL بود؛ insert **بعد از** انجامِ تغییر می‌شکست → اپراتور می‌شنید «رمز عوض نشد» در حالی که عوض شده بود | `detail ?? string.Empty` + تست رگرسیون |
| host تست سرویس‌هایی را ثبت نمی‌کرد که endpointها پارامتر می‌گیرند | پارامترِ حل‌نشده در minimal API به‌جای خطا **از request body** خوانده می‌شود؛ GET body ندارد → endpoint ساخته نمی‌شد و host بالا نمی‌آمد | ثبت `MonitoringState`، `ProjectSupervisor`، `ProbeHttpClient` و `AddHttpClient()` |
| صفحه‌ی Razor در host تست کشف نمی‌شد | application parts از نام assembly ورودی ساخته می‌شوند و زیر `dotnet test` آن نامِ test host است → `/admin` = ۴۰۴ با بدنه‌ی خالی | `AddApplicationPart(typeof(AdminEndpoints).Assembly)` |
| دو تستِ «این مسیر دو بار match نشود» با ۴۰۴ سبز می‌شدند | تستِ توخالی: ۴۰۴ هم شکایتی ندارد، پس «نبودِ جواب» را به‌عنوان پاس قبول می‌کرد | هر دو حالا جواب را استدلال می‌کنند و host تست `UseDeveloperExceptionPage` دارد |

### ۱۶.۷ باگی که از کاربر آمد: «پروژه را ساختم، ثبت نشد»

| لایه | چه اتفاقی می‌افتاد | رفع |
|---|---|---|
| مسیرِ نوشتن | پنل می‌نوشت و فقط `Invalidate()` را صدا می‌زد — کشِ revision دور انداخته می‌شد ولی snapshot جایگزین نمی‌شد. صفحه یک‌بار state را می‌خواند و **snapshotِ قبل از نوشتن** را می‌گرفت؛ چون صفحه poll ندارد، تا reload همان لیست قدیم می‌ماند | `RefreshNowAsync()` در هر ۵ نقطه‌ی نوشتن: نوشتن، بعد reload، بعد جواب |
| `IsEmptyAsync` | «ردیفی نیست» = «هرگز seed نشده». پس حذفِ آخرین پروژه هم در reload و هم در استارتِ بعدی با appsettings برگردانده می‌شد | حالا revision هم پرسیده می‌شود: فقط دیتابیسی که **هرگز** نوشته نشده به appsettings برمی‌گردد |

قاعده‌ای که از این دو بیرون آمد: **دیتابیسِ خالی یک پیکربندی است، نه یک خرابی.** وقتی
revision بالاتر از صفر و پروژه‌ها صفر هستند، اپراتور همه را پاک کرده و دیتابیس منبع
حقیقت است — پس هیچ‌چیز پایش نمی‌شود، و `/health` و لاگ هر دو می‌گویند چرا. برگشتن به
appsettings فقط برای دیتابیسِ دست‌نخورده است.

### ۱۶.۸ باگ دومِ گزارش‌شده: «پایگاه داده را ریست کنم؟» — نه (`279cc36`)

سؤالِ صاحب پروژه «آیا باید پایگاه داده را ریست کنم؟» بود و پاسخ «نه» — ولی پرسیدنِ آن
یک نقص واقعی را لو داد. لاگِ میزبان دو خطای بی‌ربط به‌نظر می‌رساند:

```
SqlException 156  Incorrect syntax near the keyword 'Trigger'   ← از CapacityEngine
SqlException 208  Invalid object name 'dbo.MetricRollups'        ← از compaction
```

هر دو یک ریشه بودند: ستون `Trigger` در `CREATE TABLE dbo.MaintenanceRuns` بدون کروشه
نوشته شده بود و `TRIGGER` واژه‌ی رزرو T-SQL است. batch تمام‌یا‌هیچ‌کاره است، پس **یک
واژه هر پنج `CREATE TABLE` را با خودش انداخت**. نتیجه: نه capacity خوانده می‌شد و نه
جدولی وجود داشت که compaction رویش کوئری بزند.

سه lâیه‌ی نقص، به ترتیب اهمیت:

1. **نگارشی** — `INSERT`ها همیشه `[Trigger]` داشتند؛ `CREATE` تنها جایی بود که نداشت.
2. **ترتیب** — `RunPassAsync` برای ساختنِ اسکما به `CapacityEngine` تکیه می‌کرد. روی
   میزبانی که تا امروز موفق سنجیده باشد درست است؛ روی اجرای نخست غلط است. حالا خودش
   می‌سازد.
3. **قابلیت‌خوانی** — شکستِ DDL فقط از زبانِ فراخوان بیرون می‌رفت، پس پیامِ «پایگاه‌داده
   قابل سنجش نیست» خوانده می‌شد. حالا خودِ اسکریپت هم لاگ می‌کند.

**چرا سه لایه‌ی نگهبان هیچ‌کدام نگرفتند:** تست‌ها SQL اجرا نمی‌کنند (پایگاه‌داده‌ای در CI
نیست) و `verify-dashboards.py` ستون‌ها را از دلِ همان `CREATE TABLE` می‌خواند و کروشه‌ها
را دور می‌اندازد — دو طرفِ معادله از یک متن تغذیه می‌شدند و با هم سازگار بودند.

**چهار تست تازه، چون چشمِ خواننده این را نمی‌گیرد:** هر create پشتِ گارد `OBJECT_ID`،
هیچ واژه‌ی رزروِ بی‌کروشه‌ای در فهرست ستون‌ها، و نبودِ `DROP`/`ALTER`/`TRUNCATE`/`DELETE`
در اسکریپت‌ها. موردِ سوم همان چیزی است که پاسخِ سؤالِ ریست است: **مانیتور هرگز چیزی را
پاک یا تغییر نمی‌دهد، فقط اضافه می‌کند** — پس دیتابیسِ نسخه‌ی ۱ دست‌نخورده می‌ماند و
جدول‌های نبود ساخته می‌شوند.

**آنچه هنوز لازم است:** پایگاه‌داده باید از قبل وجود داشته باشد (`CREATE DATABASE` هرگز
صادر نمی‌شود) و لاگین حق `CREATE TABLE` داشته باشد.

### ۱۶.۹ تأیید

**۲۴۶ تست، سبز** — `Passed! - Failed: 0, Passed: 246, Skipped: 0, Total: 246`.

۲۴۳ مورد از قبل بود (۱۷۹ از فازهای ۱ تا ۴، ۴۵ از `GrafanaDashboardTests`، و بقیه از تست‌های مسیرِ پنل، `FaultLog` و `SecretScrubber`)؛ سه موردِ بعد بودجه‌ی watchdog هستند (`ProbeControlTests`)، سه موردِ دیده‌شدنِ نوشتنِ پنل (`ProjectRegistryTests`) و سه موردِ آخر `MonitoringSchemaTests` هستند. اجرای `full` همان مجموعه را روی **ubuntu و windows** می‌گیرد و publish هم می‌سازد؛ بررسیِ رندرِ صفحه روی یکی از دو runner اجرا می‌شود چون نتیجه‌اش به سیستم‌عامل وابسته نیست.

هیچ هشداری در build باقی نمانده است: `ConfigStoreTests` که با `.GetAwaiter().GetResult()` نوشته شده بود به `IAsyncLifetime` + `await` رفت و ۱۵ هشدار `xUnit1031` از بین رفت.

علاوه بر پروژه‌ی تست #، دو بررسی خودکار دیگر در CI اجرا می‌شوند:

- `ai/tools/check-delimiters.py` — توازن براکت‌ها در ۸۲ فایل `.cs` (هشداردهنده، build را نمی‌شکند).
- `grafana/tools/verify-dashboards.py` — **build را می‌شکند** اگر: پنلی کوئری نداشته باشد، کوئری جدولی بخواند که `MonitoringSchema` هرگز نمی‌سازد، **ستونی استفاده شود که در آن جدول وجود ندارد**، متغیری اعلام‌نشده باشد، دو پنل id مشترک داشته باشند، یا فایلی رمز literal داشته باشد.

ستون‌ها از خودِ `MonitoringSchema.cs` خوانده می‌شوند، نه از کپی: اگر ستونی در لایه‌ی ذخیره‌سازی نامش عوض شود، **تست‌ها می‌شکنند** نه اینکه پنلی در production سفید شود.

> ⚠️ **هشدار رمز، که هنوز پابرجاست:** این مخزن عمومی است و رمز `sa` در تاریخچه‌ی `main` و `deployed-snapshot` هنوز عمومی است. حذف از تاریخچه‌ی این شاخه آن را برنمی‌گرداند — **همین امروز آن رمز را عوض کنید**.

### ۱۶.۱۰ داشبورد صاحب پروژه: `miqat-monitoring` (`320c71d`, `5670d7f`)

صاحب پروژه داشبورد خودش را فرستاد و گفت «مشکلات فراوانی دارد، لطفاً کامل بررسی کن —
هم از نظر قشنگی، هم کاربردی، هم سرعت، هم کارایی». بررسیِ کامل در `GRAFANA-REVIEW.md`
است (دوازده بخش). نقص ریشه‌ای یک جمله است:

> داشبورد **دو روز** داده می‌خواست و فقط `dbo.MetricSamples` و `dbo.HealthChecks`
> را می‌خواند — در حالی که قاعده‌های retention پیش‌فرض، `miqat_process_*` و
> `miqat_uptime_seconds` را **یک ساعت** و `miqat_db_*` را **شش ساعت** نگه می‌دارند.
> نموداری که هرچه باقی مانده را می‌کشد، «کم‌داده» نیست، **غلط** است: شبیه یک
> سیستمِ آرام به نظر می‌رسد.

و همان نقص، گاردها را هم لو داد: **هر دو** گارد — `verify-dashboards.py` و
`GrafanaDashboardTests.cs` — فقط `schemaVersion 39` را می‌شناختند و پنل‌ها را از
`document["panels"]` می‌خواندند. آن کلید در فرمت `dashboard.grafana.app/v2` وجود
ندارد، پس هر دو داشبورد را **صفر پنل** می‌دیدند. گارد پایتون exit صفر می‌داد
(بی‌صدا)؛ یعنی گاردی که برای گرفتنِ پنل خالی نوشته شده بود، خودش داشبورد
بررسی‌نشده را تأیید می‌کرد. حالا هر دو فرمت در هر دو گارد نرمال می‌شوند.

**چهار تصمیمی که خودم گرفتم** (صاحب پروژه گفت «هوشمند» و گزینه‌ها را رد کرد):

1. **کوئری‌ها به `dbo.MetricRollups` منتقل شدند** نه اینکه بازه کوتاه شود.
   `MetricRollups` برای همین ایندکس شده و `ValueFirst`/`ValueLast` هر bucket را
   دارد، پس `ValueLast - ValueFirst` **خودش** رشدِ counter است — یعنی آن
   ۱۴ کوئری که با `LAG` رشد را حساب می‌کردند، تابع پنجره‌ای را از دست دادند و
   سریع‌ترند. نرخِ دقیقه‌ای روی rollup بر `COUNT(*) * 60.0` تقسیم می‌شود، نه بر
   `$__interval_ms`.
2. **بازه از `now-2d` به `now-24h` آمد** — همان پنجره‌ای که لایه‌ی خام پوشش
   می‌دهد، پس پنل‌های باقی‌مانده روی خام صادق‌اند.
3. **`panel-25` (Deadlocks) و شمارِ خامِ restart منتقل نشدند.** در یک ساعت، دو
   رویداد در یک bucket در هم می‌روند و فیلتر `previous_value IS NOT NULL` نمونه‌ی
   اول را می‌بَرد. **یک عددِ غلط از یک بازه‌ی کوتاه بدتر است.**
4. **رتبه‌ی صدک‌ها از predicate تجمعیِ درست بازسازی شدند**: کوچک‌ترین `le`
   متناهی که رشدِ تجمعی‌اش `>= q × (رشدِ bucket ‎+Inf)` باشد — و هرگز جمع دوم روی
   مقادیری که خودشان تجمعی‌اند. این باگ `panel-24` بود که در شبیه‌سازی‌ها p95 را
   تا **۱۰ برابر** بزرگ‌تر از مقدار واقعی نشان می‌داد. `panel-14/15/16` که شبیه
   همین باگ به نظر می‌رسیدند، **درست** بودند.

چیزهای دیگری که درست شد: متغیر «Site» که یک پنل از ۵۶ را فیلتر می‌کرد (و
`panel-2`/`panel-5` ایندکس `IX_HealthChecks_Target_CheckedAtUtc` را seek
می‌کردند)، `panel-4` که یکی از دو جدول را می‌خواند و درباره‌ی میزبانی که scrape
غیرفعال دارد «هرگز» جواب می‌داد، هشت counter که `green@0/orange@1` داشتند و روی
بازه‌ی دو روز **دائماً نارنجی** بودند، چهار gutter در لبه‌ی راست، و پنلِ
«Start here» که توضیح‌گرِ داشبورد از **پایین** صفحه بود.

**تأیید CI روی `5670d7f`:** هر سه job سبز، **۵۰۲/۵۰۲ تست** روی هر دو runner.

> ⚠️ سه چیز **عمداً** تغییر نکرد و در بند ۱۰ِ بررسی نوشته شده: کوئری‌ها روی SQL
> Server واقعی اجرا نشده‌اند (اینجا SQL Server نیست)، `autoRefresh: 1m` دست
> نخورده، و uid دیتاسورس هنوز در ۵۵ کوئری تحت‌اللفظی است. ایندکس پوششی روی
> `MetricSamples` هم اضافه نشد — تصمیمش روی دیتابیس زنده است نه روی یک فایل.

### ۱۶.۱۱ دور دوم اصلاحات پس از اجرای واقعی روی گرافانا

وقتی صاحب پروژه فایل را روی گرافانای زنده import کرد، دو مسئله فوری دیده شد:

1. **خواندن صرف `MetricRollups` روی بازه‌ی `Last 24 hours` سه کارت `p50`/`p95`/`p99` را خالی می‌گذاشت**
   (با وجود `Average = 15.771 ms` روی `MetricSamples`)، و ۶ ساعت زنده‌ی پنل‌های
   Database (`*_db_*`) نیز در `MetricRollups` نبود. دلیل: `CompactionEngine` فقط
   ردیف‌هایی را خلاصه می‌کند که از `RawRetentionMinutes` گذشته باشند (۲۴ ساعت برای
   `*` و ۶ ساعت برای `*_db_*`). **راه‌حل:** هر ۱۱ پنلِ rollupشده به همراه
   `panel-17` (`Average response time`) و annotation `API restarts` به الگوی دو-لایه
   تبدیل شدند: `MetricRollups` برای `BucketStartUtc < MIN(MetricSamples.CollectedAtUtc)`
   و `MetricSamples` برای دنباله‌ی زنده، بدون همپوشانی و بدون گپ روی هیچ بازه‌ای.
2. **متغیر `target` هنوز روی `Web.Api` بود** در حالی که نام targetهای میزبان به `api`،
   `app` و `landing` تغییر کرده بود؛ پیش‌فرض `target` به `api` و query آن به ۷ روز
   اخیر محدود شد، و `panel-25` (`Deadlocks`) `ISNULL(..., 0)` گرفت تا به‌جای خانه‌ی
   خالی `0` نمایش دهد.

همچنین روی داده‌ی زنده مشاهده شد که `OPTIONS`های CORS با GUID و تاریخ واقعی در labelِ
`route` ثبت می‌شوند (بیش از ۶۰ سری مجزا) و `GET /favicon.ico` صددرصد خطا می‌دهد —
ثبت در `TODO.md` (بند `J6`) برای اصلاح در خود Miqat API.

### ۱۶.۱۲ دور سوم اصلاحات: رفع باگ‌های شمارش counterها و ری‌استارت (`LAG` و تولد سری)

پس از مقایسه‌ی خروجی `/metrics` زنده‌ی Miqat API با گرافانا (`Last 24 hours`)
مشخص شد سه باگِ SQL در ۴۴ پنل شمارشی (و `API restarts`) باعث پنهان‌ماندن یا
نصفه‌شمارش‌شدنِ رویدادهای کم‌تکرار و پس از ری‌استارت شبانه می‌شوند:

1. حذف سطر اول با `WHERE previous_value IS NOT NULL` بعد از `$__timeFilter`
   نخستین رخدادِ سری‌های برچسب‌دار (`PUT .../status`، `kavenegar`، `sms_sent`،
   `INSERT` و `UPDATE` پس از قطع ۶ساعته) و سطر لبه‌ی `$__from` را می‌انداخت.
2. شرط `[Value] >= previous_value` پس از ری‌استارت شبانه وقتی مقدار جدید هنوز از
   پروسه‌ی دیروز بیشتر نشده (`1 >= 1` یا `placement_applied` که `2` به‌جای `1` بود)
   ری‌استارت را تشخیص نمی‌داد.
3. `panel-10/19/29` هنگام ریست `ELSE 0` داشتند، `panel-19/23/29` سری‌های راکد
   با `Mean`/`Max` خالی را در legend نگه می‌داشتند، `panel-21/22` روی گروه تک‌نمونه
   `span_minutes` ناقص داشتند، و در رول‌آپِ ساعت قطع همپوشانی با خام و یک شرط اضافی
   پس از ساعت ری‌استارت وجود داشت.

همه‌ی ۴۴ پنل شمارشی به همراه بخش دو-لایه‌ی `rollup_boundary.end_utc` از طریق
`ai/tools/fix-miqat-dashboard.py` بازنویسی و با شبیه‌سازی SQLite روی بازه‌های
`1h`/`6h`/`24h`/`48h` و گاردهای مخزن راستی‌آزمایی شدند.

