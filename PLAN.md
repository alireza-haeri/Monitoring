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

- **میزبانی:** static files در `wwwroot/admin` + minimal API زیر `/admin/api/*` — بدون buildchain JS (vanilla JS یا Alpine از CDN… نه — آفلاین‌پسند: JS سبک محلی)، بدون وابستگی جدید.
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
- `/health` بی‌نام با语义 ۲۰۰/۵۰۳ — هر uptime-monitor بیرونی بتواند زنده‌اش نگه دارد و در صورت نیاز host را restart کند.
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
| **۱. موتور ذخیره‌سازی v2** (تک‌پروژه، config از appsettings) ✅ | Capacity Engine + Retention Policy + Compaction v2 + جداول rollup + `/health` گسترش‌یافته + **پروژه تست** (policy engine، پارسر، chunking) | با داده synthetic: رشد پایدار زیر بودجه؛ compaction چندباره در روز؛ تست‌ها سبز — **کد و ۷۳ تست نوشته و commit شد؛ کامپایل و اجرای تست‌ها منتظر `dotnet` روی ماشین شماست** |
| **۲. Config DB + چندپروژه** | جداول config، Registry، hot-reload، seed از appsettings، ایزولاسیون | دو پروژه نمونه با DBهای جدا هم‌زمان؛ تغییر فاصله بدون restart اعمال شود |
| **۳. پنل ادمین** | login+rate-limit، CRUD کامل، ظرفیت، Compact now | از مرورگر: افزودن target جدید و دیدن داده‌اش در `/health` ظرف < ۱ دقیقه |
| **۴. سخت‌سازی** | watchdog/backoff/global handlers، تست بار، مستندات | kill/random-failure injection: host هرگز نمی‌میرد؛ بازیابی خودکار |
| **۵. Grafana** (موکول به شما — بعد از بقیه) | پنل‌های rollup-aware، حذف وابستگی به IsCompacted، تولید با اسکریپت + verifier | داشبورد قدیمی + جدید هم‌زمان کار کنند |

**ترتیب تحویل:** فاز ۰+۱ با هم (هسته‌ی مشکل فعلی)، بعد ۲، بعد ۳، بعد ۴. فاز ۵ هر وقت شما گفتید.

### وضعیت فعلی (به‌روزرسانی ۱۴۰۴/۰۹/۱۲)

**فاز ۰ و ۱ تمام و *تأییدشده* هستند.** برخلاف دفعه‌ی قبل، این بار کامپایل و تست واقعاً انجام شد — از طریق GitHub Actions، چون در این محیط `dotnet` نصب نیست:

- هر push روی `.github/workflows/build.yml` را اجرا می‌کند: restore، build، **۷۳ تست** و publish روی **ubuntu و windows**.
- آخرین وضعیت: **هر دو سبز**. یعنی پروژه کامپایل می‌شود، همه‌ی تست‌ها پاس می‌شوند و خروجی publish ساخته می‌شود.
- لاگِ runner از اینجا قابل خواندن نیست (از هاست blob سرو می‌شود)، برای همین `tools/ci-diagnostics.sh` خطاهای کامپایل و تست را به **annotation** تبدیل می‌کند که از طریق API خوانده می‌شود. با همین، هفت خطای کامپایل و شش انتظارِ غلطِ تست پیدا و اصلاح شد.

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