# بررسی کامل داشبورد Grafana — `miqat-monitoring`

تاریخ: ۱۴۰۴/۰۹/۱۳ (۲۰۲۶-۱۲-۰۴)
ورودی: `dashborad.json` در ریشه‌ی مخزن (۷٬۱۶۳ خط، ۵۶ پنل، ۱۰ ردیف،
`apiVersion: dashboard.grafana.app/v2`)
خروجی: `grafana/dashboards/miqat-monitoring.json`

هر ادعای این سند به یک فایل در همین مخزن برگردانده شده است، نه به حدس. شماره‌ی خط‌ها از
همان نسخه‌ای گرفته شده که بررسی شد.

---

## ۰. امنیتی‌ترین چیزی که موقع pull پیدا شد

`main` **عمومی** است و در درختش `Web.Monitoring/grafana/.env` وجود دارد. این فایل الگو نیست:

| کلید | طول مقدار واقعی | طول در `.env.example` |
|---|---|---|
| `MSSQL_PASSWORD` | ۱۶ | ۹ |
| `GRAFANA_ADMIN_PASSWORD` | ۵ | ۹ |

خودِ همان فایل در خط اولش می‌گوید *".env is git-ignored: it holds the SQL Server password
and the Grafana admin password. Never commit it."* و `.gitignore` در `main` هیچ قاعده‌ای برای
`.env` نداشت. فایل در کامیت `8aeb643` اضافه شده و آن کامیت هنوز نوک `main` است.

**رمزها باید عوض شوند.** حذف فایل کافی نیست؛ در تاریخچه می‌ماند.

گاردی که اضافه شد (`grafana/tools/verify-dashboards.py` → `check_secrets`): هر `.env`ی که
**ردیابی شده باشد** و با `.env.example`ش فرق داشته باشد، خطاست. این بررسی روی index گیت اجرا
می‌شود، نه روی `.gitignore` — چون فایلی که یک بار ردیابی شده، با هیچ `.gitignore` بعدی از
ردیابی در نمی‌آید.

شاخه‌ی کار همین را بسته: `Web.Monitoring/grafana/` حذف شده، `.gitignore` خط ۴۱ `.env` را
می‌پوشاند، و `check_secrets` جلوی تکرارش را می‌گیرد.

---

## ۱. نقص ریشه‌ای: پنجره‌ی ۲ روزه در برابر retention

داشبورد `from: now-2d` داشت و **فقط** `dbo.MetricSamples` و `dbo.HealthChecks` را
می‌خواند. پروژه‌ی صاحب‌کار ۹ قاعده‌ی retention دارد که همان
`RetentionOptions.BuildDefaultRules()` است (`Web.Monitoring/Configuration/RetentionOptions.cs:82-179`):

| الگو | خام | لایه‌های خلاصه |
|---|---|---|
| `*_in_flight`، `*_uptime_seconds`، `*_process_*` | **۶۰ دقیقه** | ۶۰ دقیقه / ۲ روز |
| `*_business_*`، `*_otp_*`، `*_subscription_*` | ۲٬۸۸۰ دقیقه | ۵د/۱۴روز، ۶۰د/۹۰روز، ۱۴۴۰د/۳۶۵روز |
| `*_http_route_*`، `*_db_*` | **۳۶۰ دقیقه** | ۱۵د/۷روز، ۶۰د/۶۰روز |
| `*` | ۱٬۴۴۰ دقیقه | ۶۰ دقیقه / ۳۰ روز |

پس در بازه‌ی ۴۸ ساعته: پنل‌های `miqat_process_*` و `miqat_uptime_seconds` **۹۸٪** خالی،
پنل‌های `miqat_db_*` **۸۷.۵٪** خالی، و بقیه **نصف**. نمودار خالی «سیستم بی‌مشکل» به نظر
می‌رسد — که بدترین شکست ممکن برای ابزاری که کارش گفتنِ مشکل است.

**نکته‌ی مهم:** هر متریکِ این داشبورد یک لایه‌ی rollup دارد که حداقل ۲ روز را پوشش می‌دهد.
یعنی راه‌حل از قبل ساخته شده بود و فقط استفاده نشده بود.

### کاری که شد

- بازه‌ی پیش‌فرض `now-2d` → **`now-24h`** (برابر با retention لایه‌ی خام).
- پنل‌هایی که retentionشان از بازه کوتاه‌تر است به `dbo.MetricRollups` منتقل شدند:
  `panel-14/15/16` (صدک‌ها)، `panel-21/22/23/24/26` (دیتابیس)، `panel-60/61/62` (ظرفیت)
  و annotation «API restarts».
- بقیه روی خام می‌مانند: با بازه‌ی ۲۴ ساعته کامل پوشش داده می‌شوند و جزئیات‌شان را از دست
  نمی‌دهند.

`dbo.MetricRollups` به ازای هر `(bucket, metric, labels)` شامل `ValueFirst` و `ValueLast` است
(`MaintenanceSql.cs:127-143`). برای یک شمارنده این جفت دقیقاً همان «رشد» است که پنل‌های خام
با `LAG` حساب می‌کردند — یعنی **لایه‌ی rollup قبلاً تفریق را انجام داده است**، و کوئری‌های
منتقل‌شده از این‌جور کوتاه‌ترند و هیچ تابع پنجره‌ای ندارند.

---

## ۲. ریاضی غلط: `panel-24` «۹۵th percentile command time»

با سه توزیع هیستوگرام شبیه‌سازی شد (`/tmp`، پایتون):

```
حالت ۱ — دمِ نازک (۹۵٪ زیر ۰.۰۱ ثانیه)
   p95 درست = 0.01      panel-24 = 0.1     ✗ ده برابر
حالت ۲ — پخش‌شده
   p50 درست = 0.1       panel-24 = 0.5     ✗
   p95 درست = 2.5       panel-24 = 5.0     ✗ دو برابر
حالت ۳ — p95 بیرون از آخرین bucket متناهی
   p95 درست = قابل حل نیست   panel-24 = 1.0  ✗ عددی که وجود ندارد
```

دو خطای روی‌هم‌افتاده:

1. **مخرج کسره غلط.** در CTE به نام `growth` ردیف‌های `le='+Inf'` حذف شده بودند، بعد
   `total` برابر `SUM(observations) FROM buckets` بود. ولی هر `observations` **خودش یک
   شمارش تجمعی است**؛ جمع‌شان می‌شود حدود `تعداد_bucket × تعداد_درخواست` — در شبیه‌سازی‌ها
   ۱.۵× تا ۵.۷× بزرگ‌تر از واقع.
2. **دو بار تجمیع.** زیرکوئری وابسته
   `(SELECT SUM(observations) FROM buckets AS inner_buckets WHERE inner_buckets.upper_bound <= buckets.upper_bound)`
   روی مقادیری که از قبل تجمعی‌اند، یک جمع تجمعی‌ی دیگر می‌کشد.

### و برعکسِ حدس اولیه: `panel-14/15/16` فرمولشان **درست** بود

`grow_k >= q * total` در آن سه پنل درست است، چون `grow_k` شمارش تجمعیِ بازه است و `total`
رشدِ `+Inf` یعنی کل درخواست‌ها. ولی دو مشکل واقعی داشتند:

- **وقتی صدک از آخرین bucket متناهی بیرون می‌افتد، `TOP (1)` چیزی پیدا نمی‌کند و پنل
  «No data» می‌شود** — بی‌آنکه بگوید جواب «جایی بالای X ثانیه» است. در حالت ۲ و ۳ شبیه‌سازی
  برای p95 و p99 همین اتفاق افتاد. این در SQL جدید صریحاً مستند شد.
- **به یک تبدیلِ شکننده تکیه کرده بود:** `total` را از `WHERE upper_bound IS NULL` می‌گرفت،
  یعنی فرض می‌کرد `TRY_CAST('+Inf' AS FLOAT)` برابر `NULL` می‌شود. حالا `+Inf` **با متن خودش**
  انتخاب می‌شود (`WHERE le_text = '+Inf'`)، پس درستی پنل به «عجله‌ی نکردنِ یک تبدیل» وابسته نیست.

**یک ناسازگاری که از بین رفت:** `panel-24` و `panel-14/15/16` دو تعریف متفاوت از `total`
برای یک مفهوم واحد داشتند. حالا هر چهار یکی هستند.

---

## ۳. متغیر «Site» یک پنل از ۵۶ را فیلتر می‌کرد

متغیر `target` تعریف شده بود، همیشه visible (`hide: dontHide`)، با
`refresh: onTimeRangeChanged` — و فقط `panel-3` از آن استفاده می‌کرد
(`${target:sqlstring}`). تنها جای دیگری که کلمه‌ی `target` در کوئری‌ها آمده بود
`JSON_VALUE(Labels, '$.target')` بود: یک **برچسب** در متریک تماس‌های خروجی، که تصادفاً
هم‌نام متغیر است.

- `panel-2` «Availability (range)» کامنتش می‌گفت *«per site»* ولی نه `Target` را فیلتر می‌کرد
  نه `GROUP BY Target` داشت: یک عدد روی **همه‌ی سایت‌های مخلوط با هم**.
- `panel-5` «Service status timeline» وابستگی‌های همه‌ی سایت‌ها را با هم می‌کشید.
- `panel-1` عمداً همه‌ی سایت‌ها را نشان می‌دهد (جدول مقایسه‌ای است) و **باید** فیلتر نشود.

### کاری که شد

- `panel-2` و `panel-5` به `${target:sqlstring}` فیلتر شدند.
- `panel-1` دست‌نخورده ماند و در توضیحش نوشته شد که چرا عمداً فیلتر نمی‌شود.
- برچسب متغیر `Site` → **`Site (health panels)`** تا وعده‌اش با کارش یکی شود.

---

## ۴. `panel-4` «Monitor freshness» یک collector را نمی‌دید

فقط `dbo.MetricSamples` را می‌خواند. ولی این دو جدول را **دو collector متفاوت** می‌نویسند:
`ApiMetricsCollectorService` و `HealthProbeService`. میزبانی که scrape‌ی متریکش خاموش باشد
ولی probeهای سلامتش کار کنند، سطر تازه‌ی `HealthChecks` و سطر قدیمیِ `MetricSamples` دارد —
و این پنل که «قبل از باور کردن هر پنل دیگر این را ببین» نوشته شده، در همان وضعیت به
«هیچ» پاسخ می‌دهد.

**این دقیقاً وضعیت میزبان صاحب‌کار است:** صفر probe و صفر target پیکربندی شده.

حالا هر دو جدول را با `MAX` روی `UNION ALL` می‌خواند و تازه‌ترین را برمی‌دارد.

---

## ۵. رنگی که چیزی گزارش نمی‌کرد

**۳۴ پنل از ۵۶** آستانه‌ی پیش‌فرض Grafana (`green@0, red@80`) را داشتند. ولی بررسی
`thresholdsStyle` نشان داد بیشترشان **مطلقاً بی‌اثر** بودند:

- **۲۲ پنل timeseries:** همه `thresholdsStyle.mode = "off"` → آستانه هیچ رنگی نمی‌کشد.
  (پس ادعای «panel-60 همیشه قرمز است» که در بررسی اولیه گفتم **غلط بود** — آن پنل
  timeseries است و آستانه‌اش بی‌اثر. تصحیح شد.)
- **۱۱ پنل table:** همه `cellOptions.type = "auto"` و بدون override
  `color-background` → بی‌اثر. تنها استثنای خوش‌طرح: `panel-1` روی ستون `Status`
  `color-background` دارد و mappingش هر پنج وضعیت را می‌پوشاند
  (Healthy/Degraded/Unhealthy/Unreachable/Unknown) — این درست طراحی شده.

**۹ پنل واقعاً اشتباه رنگ می‌کردند** و اصلاح شدند:

| پنل | قبل | بعد | چرا |
|---|---|---|---|
| `panel-33/34/35/36/41/42/43/44` | `green@0, orange@1` | یک گام خنثی | شمارنده‌های تجاری؛ در بازه‌ی ۲ روزه «≥۱» تقریباً همیشه برقرار است، پس **نارنجی دائمی** = هشدار الکی. آستانه‌ی واقعی به حجم واقعی آن سایت نیاز دارد که از اینجا قابل دانستن نیست. |
| `panel-17` | تک‌گام `text@0` | `green@0, orange@1, red@5` | میانگین ثانیه؛ هم‌مقیاس با p95/p99 بالای سرش. قبل هیچ رنگی نداشت. |

---

## ۶. چیدمان

هیچ هم‌پوشانی و هیچ پنلی خارج از شبکه‌ی ۲۴ ستونی نبود — این بخش درست بود. ولی **۴ ردیف**
یک gutter سمت راست داشتند:

| ردیف | قبل | بعد |
|---|---|---|
| Database | `panel-23` هشت ردیف عمیق در کنار دو پنل شش‌ردیفی → y=14..15 نیمه‌پر | `panel-24/25` → h=8 |
| teaching and finance | `panel-46` پنج ردیف در کنار `panel-47` شش‌ردیفی → y=18 نیمه‌پر | `panel-46` → h=6 |
| SMS and background jobs | ستون provider سه ردیف زودتر تمام می‌شد → y=11..13 | `panel-54` → h=9 |
| Quality gates and capacity | `panel-63` هشت ردیف در کنار `panel-62` شش‌ردیفی → y=22..23 | `panel-62` → h=8 |

`panel-65` «Start here» که راهنمای خواندن کل داشبورد است **آخرین ردیف** بود و ۲۴×۱۵
(بسیار بلند). به ردیف اول منتقل شد با h=10.

---

## ۷. سرعت و کارایی — و چیزی که تغییر نکرد

| | |
|---|---|
| تعداد کوئری | ۵۵ (۵۶ پنل، یکی text) |
| `autoRefresh` | `1m` → ۳٬۳۰۰ کوئری در ساعت |
| با `LAG(...) OVER (PARTITION BY Labels ...)` | ۴۶ از ۵۵ |
| با `JSON_VALUE` | ۴۵ از ۵۵ |

**۱۴ کوئری، `LAG` را از دست دادند** (همان‌هایی که به rollup منتقل شدند). بقیه ماندند، چون با
بازه‌ی ۲۴ ساعته درست کار می‌کنند و جزئیات دقیقه‌ای می‌دهند که لایه‌ی rollup ندارد.

ایندکس‌ها از `Web.Monitoring/Storage/MonitoringSchema.cs`:

- `MetricSamples`: `IX_MetricSamples_CollectedAtUtc (CollectedAtUtc)` و
  `IX_MetricSamples_MetricName (MetricName, CollectedAtUtc)`. هیچ‌کدام `Value` یا `Labels`
  را پوشش نمی‌دهند → هر سطر یک key lookup به ایندکس خوشه‌ای. **این را تغییر ندادم**، چون
  افزودن ایندکس روی جدولی با ۴۸۱٬۵۶۳ سطر یک تصمیم روی دیتابیس زنده‌ی شماست، نه یک فایل
  در مخزن. اگر خواست، اسکریپتش را می‌نویسم.
- `HealthChecks`: فقط `IX_HealthChecks_Target_CheckedAtUtc (Target, CheckedAtUtc)`.
  **هیچ ایندکسی با `CheckedAtUtc` به‌عنوان ستون اول نیست.** امروز با ۶٬۱۱۵ سطر ارزانی است.
- `MetricRollups` / `HealthRollups`: ایندکس‌هایشان درست است
  (`(BucketStartUtc, BucketMinutes)` و `(MetricName, BucketStartUtc)` / `(Target, BucketStartUtc)`).

`panel-5` هنوز سنگین‌ترین پنل است: `ISJSON` + `OPENJSON` + `JSON_VALUE` روی
`Payload NVARCHAR(MAX)` تک‌تک سطرهای بازه، بدون `TOP`. و `DeduplicatePayloads`
پیش‌فرض `false` است (`StorageOptions.cs:58`) پس هر سطر payload کامل دارد.

---

## ۸. چیزهایی که خوب بودند و دست نخوردند

انصافاً فایل بدی نبود، و بعضی تصمیم‌هایش درست‌تر از استاندارد بودند:

- **توضیح پنل‌ها درجه‌یک است** — نمی‌گوید «این چیست»، می‌گوید «چرا این را نگاه می‌کنی».
- `panel-4` عمداً بازه‌ی خودش را ۲۴ ساعت می‌گیرد با دلیل مستند: *«a range of "last 15
  minutes" with no samples would report the reassuring nothing instead of the problem»*.
- `panel-1` عمداً از بازه بیرون است (۷ روز) با دلیل مستند.
- `cursorSync: Crosshair` گذاشته شده.
- نام ردیف‌ها توصیفی‌اند («The product: admission funnel» نه «Row 3»).
- الگوی `CASE WHEN [Value] >= previous_value THEN [Value] - previous_value ELSE [Value] END`
  برای مقابله با reset شمارنده، همه‌جا درست پیاده شده — و در کوئری‌های rollup جدید هم حفظ شد.
- `panel-3` و `panel-5` از `OPENJSON(Payload, '$.entries')` استفاده می‌کنند. کامنت `panel-3`
  می‌گوید Miqat dictionary می‌نویسد و health.json استاتیکِ Web.Ui آرایه. **برای داده‌ی خودِ
  شما این درست است** و آن را عوض نکردم؛ ولی اگر روزی سایتی آرایه‌ای بنویسد، آن سایت در
  timeline نامرئی می‌ماند.

---

## ۹. گاردی که اضافه شد

**دو گارد وجود داشت و هر دو یک نقص واحد داشتند.** `grafana/tools/verify-dashboards.py`
و تست‌های `Web.Monitoring.Tests/GrafanaDashboardTests.cs` هر دو **فقط**
`schemaVersion 39` را می‌فهمیدند. روی یک فایل `dashboard.grafana.app/v2` یک داشبورد
خالی می‌دیدند، هیچ مشکلی گزارش نمی‌کردند، و **build سبز می‌شد روی فایلی که هرگز نگاه
نشده بود.** این همان شکستی است که خودِ اسکریپت در هدرِ خودش وعده‌ی جلوگیری از آن را
می‌دهد. تفاوت دو گارد: پایتون با یک هشدار و exit صفر رد می‌شد (یعنی بی‌صدا)، و
تست‌های C# با «`miqat-monitoring.json` has no `uid`» می‌شکستند — یعنی این یکی لااقل
صدایی کرد، ولی به قیمتِ قرمز شدن build روی دلیلی که به داشبورد ربطی نداشت.

اضافه شد:

1. **لایه‌ی نرمال‌سازی** — هر دو فرمت به یک ساختار خوانده می‌شوند (`normalize_v39` /
   `normalize_v2`).
2. **بررسی چیدمان** — هم‌پوشانی و خروج از شبکه ۲۴ ستونی = خطا؛ gutter = هشدار.
3. **بررسی retention در برابر بازه** — برای هر متریک، پنجره‌ی خامِ قاعده‌ی پیش‌فرض با
   `timeSettings.from` مقایسه می‌شود. اگر بازه بلندتر باشد و پنل لایه‌ی خلاصه را نخوانده
   باشد = خطا. **این همان نقصی است که کل این بررسی را راه انداخت.**
4. **`strip_noise` بازنویسی شد** — قبلاً کامنت را حذف نمی‌کرد، پس هر داشبوردی که SQLش را
   توضیح می‌داد صدها خطای اشتباه می‌داد (و گاردی که این‌طور پارس می‌کند غیرفعال می‌شود).
   حالا کاراکتربا‌کاراکتر اسکن می‌کند و `--`، `/* */` (تودرتو)، رشته‌ها با `''` فراری،
   `N'...'`، شناسه‌ی داخل براکت و `$var`/`${var:fmt}` را می‌شناسد.
5. **نام‌های CTE و ستون‌های جدول مشتق‌شده** — `WITH growth AS (` و
   `AS stages (stage, sort_order)` قبلاً «ستونِ اشتباه» گزارش می‌شدند.
6. **`VARIABLE_PATTERN`** حالا `${target:sqlstring}` را هم می‌گیرد.
7. **بررسی datasource** — ناسازگاری بین کوئری‌ها = خطا؛ نام‌گذاری تحت‌اللفظی = هشدار.
8. **بررسی `.env` ردیابی‌شده** (بند ۰).

### وضعیت فعلی گاردها

اجرای محلی (بدون build، چون toolchain ‏.NET در این محیط نیست):

```
check-delimiters.py     83 files: every delimiter balances
check-sql.py            21 SQL constants clean
verify-dashboards.py    2 dashboard(s) verified   (۱ هشدار: datasource تحت‌اللفظی)
check-admin-page.mjs    8 sections, signs in, creates a project
bash -n build.sh        ok
```

و آنچه CI روی کامیت `5670d7f` تولید کرد — هر سه job سبز:

```
schema against SQL Server     success
full (ubuntu-latest)          success   Passed! Failed: 0, Passed: 502, Total: 502
full (windows-latest)         success   Passed! Failed: 0, Passed: 502, Total: 502
```

۵۰۲ در برابر ۲۵۷ پیش از این کار: چون هر دو داشبورد حالا زیر همه‌ی theory‌ها خوانده
می‌شوند (۵۶ + ۱۲ پنل)، شمار case‌ها چند برابر شد.

---

## ۱۰. یافته‌ی پس از اجرا روی گرافانای زنده (دور دوم اصلاحات)

پس از import فایل روی گرافانای واقعی (بازه‌ی پیش‌فرض `Last 24 hours`)، چهار نکته مستقیم از داده‌ی زنده دیده شد:

1. **`panel-14/15/16` (`p50`, `p95`, `p99`) خالی بودند و `panel-17` (`Average`) مقدار `15.771 ms` داشت.**
   دلیل: `miqat_http_request_duration_seconds_bucket` با قانون پیش‌فرض `*` مچ می‌شود (`RawRetentionMinutes = 1440` یعنی دقیقاً ۲۴ ساعت). تا عمر داده از ۲۴ ساعت نگذرد compaction چیزی را به `MetricRollups` نمی‌برد؛ پس روی بازه‌ی `Last 24 hours` هنوز صفر سطر برای این متریک در `MetricRollups` بود و کل ۲۴ ساعت در `MetricSamples` قرار داشت. همین نقص با شدت کمتر در بخش Database هم بود (`*_db_*` شش ساعت خام نگه می‌دارد و بنابراین ۶ ساعت زنده‌ی اخیر وارد `MetricRollups` نشده بود).
   **راه‌حل:** هر ۱۱ پنلِ rollup‌شده + `panel-17` (`Average response time`) + annotationِ `API restarts` دو-لایه شدند:
   - `dbo.MetricRollups` برای `BucketStartUtc < MIN(MetricSamples.CollectedAtUtc)` (ساعاتِ خلاصه‌شده و حذف‌شده)، `UNION ALL`
   - `dbo.MetricSamples` برای ادامه‌ی زنده که هنوز rollup نشده است.
   چون `CompactionEngine` بلافاصله پس از commit هر span آن را از `MetricSamples` پاک می‌کند، `MIN(CollectedAtUtc)` یک Index Seek روی `IX_MetricSamples_MetricName` است و دو لایه بدون همپوشانی و بدون گپ به هم می‌رسند. روی بازه‌ی ۲۴ ساعته، ۶ ساعته و ۷ روزه هر دو پاسخ دقیق می‌دهند.
2. **نام targetهای health تغییر کرده است (`Web.Api` → `api`, `app`, `landing`).**
   `current` متغیر `target` به `"api"` تغییر یافت و کوئری dropdown به ۷ روز اخیر محدود شد (`CheckedAtUtc > DATEADD(day, -7, SYSUTCDATETIME())`) تا targetهای بازنشسته لیست را شلوغ نکنند.
3. **`panel-25` (`Deadlocks (range)`) به جای `0` جای خالی نشان می‌داد** وقتی ددلاکی نبود — `ISNULL(..., 0)` اضافه شد.
4. **ناهنجاری کشف‌شده در داده‌ی زنده‌ی Miqat API (بیرون از داشبورد):**
   در `Response time per minute by route` بیش از ۶۰ سریِ تک‌تک برای درخواست‌های `OPTIONS` با GUID و تاریخ واقعی ثبت شده بود (مثل `OPTIONS /api/v1/evaluation-criteria/{guid}`) در حالی که `GET/POST/PUT/DELETE` از route template تمیز استفاده می‌کردند، و `GET /favicon.ico` با خطای ۱۰۰٪ قله‌ی خطای دقیقه‌ای را به ۵۰٪ می‌رساند. این مورد به `TODO.md` (بند `J6`) اضافه شد تا در کد خود Miqat API رفع شود.
5. **دور سوم — رفع ۳ باگِ شمارش counterهای Prometheus در ۴۴ پنل + `API restarts`:**
   مقایسه‌ی مستقیم `/metrics` زنده‌ی Miqat API با نمایش گرافانا (`Last 24 hours`، بعد از ری‌استارت شبانه‌ی `21:56`) نشان داد رویدادهای کم‌تکرار و پس از ری‌استارت (`PUT .../status`, `kavenegar`, `sms_sent ClassAssigned`, `placement_applied=2`, `INSERT=2`, `UPDATE=1`) صفر یا ناقص دیده می‌شوند. در این بازنویسی:
   - `LAG` روی کل پنجره‌ی باقی‌مانده و پیش از `$__timeFilter` محاسبه می‌شود.
   - `scrape_state` با متریک‌های مرجعِ هم‌رده یا کوتاه‌تر در retention (`REF_6H` برای `*_db_*`, `REF_24H` / `REF_24H_ROLLUP` برای HTTP/Outbound، `REF_48H` برای رویدادهای کسب‌وکار) تولد واقعی سری (`st.prev_scrape IS NOT NULL` → شمارش `[Value]`) را از شروع بازه‌ی حذف‌شده در لبهٔ retention (`st.prev_scrape IS NULL` → `0`) تفکیک می‌کند و ری‌استارت‌های با `[Value] >= previous_value` (هم پس از غیبت بین اسکریپ‌ها با `previous_at < st.prev_scrape` و هم همزمان با افت پیوسته‌ی شمارنده‌های مرجع در `restart_marks`) دقیق شمارده می‌شوند.
   - دو-لایه‌ها از `rollup_boundary.end_utc` (همسو با `$__timeFilter(BucketStartUtc)`) استفاده می‌کنند تا باکت ساعت لبه‌ی قطع نه دوبار شمرده شود و نه در ساعت اول حذف گردد؛ همچنین ری‌استارت‌های بین باکت‌های `MetricRollups` (`ValueFirst < prev_last`) در `panel-62` و annotation لحاظ شدند.
   - `panel-10`, `panel-19`, `panel-29` از `ELSE 0` به `ELSE [Value]` اصلاح شدند؛ `panel-21/22` با `effective_prev_at` نرخ دقیق می‌گیرند؛ و `panel-19/23/29` با `active_series` (`HAVING SUM(count_growth) > 0`) فقط مسیرها/سرویس‌های فعال در بازه را در legend نگه می‌دارند.

---

## ۱۱. چیزی که تأیید نشده باقی می‌ماند

اینها را **نتوانستم** در این محیط راستی‌آزمایی کنم و نباید وانمود کنم شده:

1. **کوئری‌های جدید هنوز روی SQL Server واقعی اجرا نشده‌اند.** در این محیط `sqlglot` و SQL Server وجود ندارد؛ همه‌ی گاردهای مخزن (`verify-dashboards.py`, `check-delimiters.py`, `check-sql.py`) پاس شدند و ۵۴ کوئری غیر-`OPENJSON` روی SQLite (با شبیه‌سازی کامل بازه‌های `1h`/`6h`/`24h`/`48h` و ری‌استارت سریع زیر ۶۰ ثانیه و `1 == 1`) راستی‌آزمایی شدند، اما اجرای واقعی روی SQL Server فقط پس از import مجدد روی گرافانای کاربر قطعی می‌شود.
2. **`autoRefresh: 1m` دست‌نخورده ماند.** ۵۵ کوئری در دقیقه روی دیتابیس زنده‌ی شماست.
   کاهشش به `5m` یک تصمیم درباره‌ی بار سرور شماست، نه درباره‌ی صحت داشبورد.
3. **uid دیتاسورس `cg5k36rlzrvnke` هنوز تحت‌اللفظی است** در هر ۵۵ کوئری. افزودن یک
   متغیر datasource به یک export v2 کاری است که در این محیط نمی‌توانم شکلش را تأیید کنم،
   پس به هشدار تبدیل شد نه خطا.

---

## ۱۲. فایل‌ها

| مسیر | نقش |
|---|---|
| `grafana/dashboards/miqat-monitoring.json` | داشبورد اصلاح‌شده (جای `dashborad.json` ریشه را گرفت تا CI بررسی‌اش کند) |
| `ai/tools/fix-miqat-dashboard.py` | اسکریپتی که این تغییرات را تولید می‌کند — قابل اجرا و بازبینی، به‌جای ویرایش دستیِ ۷٬۱۶۳ خط JSON |
| `ai/tools/inspect-v2-dashboard.py` | داشبورد v2 را به شکل خوانا چاپ می‌کند: چیدمان، هر کوئری، و پنجره‌ی retention هر متریک |
| `grafana/tools/verify-dashboards.py` | گاردِ CI، گسترش‌یافته برای v2 + چیدمان + retention |
