# TODO — وضعیت کار جاری

> مبنا: `PLAN.md` (فازهای ۰ تا ۵ تمام) + خواسته‌ی صاحب پروژه درباره‌ی Razor Pages.
> این فایل فقط برای مدیریت کار است؛ محصول نیست.

## قانون مسیر (خارج نشویم)

- بک‌اند `/admin/api/*` دست‌نخورده می‌ماند؛ فقط لایه‌ی نمایش عوض شده (Razor Pages).
- یک پروژه: `Web.Monitoring`. نه پروژه‌ی دوم، نه GitHub Pages.
- DDL جداول `MetricSamples` / `HealthChecks` بایت‌به‌بایت ثابت (داشبورد ۸۲ پنلی).
- هر پروژه‌ی تحت پایش = یک دیتابیس جدا؛ هرگز به دیتابیس خودِ اپلیکیشن وصل نمی‌شویم.
- هیچ سایزی hard-code نمی‌شود؛ رمز پنل hash می‌شود؛ عمده تنظیمات داینامیک.
- تست‌ها از طریق CI (اینجا `dotnet` نیست)؛ تغییرِ کوچک → تستِ کوچک.

---

## A. سبز شدن CI — حل شد

- [x] A1. خواندن PLAN و بررسی وضعیت مخزن
- [x] A2. پیدا کردن دلیل واقعی خطا (`ci-diagnostics.sh` اصلاح شد؛ خطا بیرون آمد)
- [x] A3. review فایل‌های درگیر: دو دلیلِ جدا پیدا شد، نه یکی
- [x] A4. رفع ریشه‌ای و commit — `125f44c`، `ba5dec6`
- [x] A5. `quick` سبز: **۲۴۰ تست، صفر خطا، صفر هشدار** (`b368848`)

دو باگِ پشت‌سرهم، هر دو از جنس «host تست با host واقعی فرق دارد»:

1. **پارامترِ حل‌نشده در DI، به‌جای خطا، به body تبدیل می‌شد.** حداقلی‌API
  (`MapGet("/api/state", GetState)`) پارامتر `ProjectSupervisor` و `MonitoringState`
   می‌گیرد؛ این‌ها در host ثبت نشده بودند. فریمور آن‌ها را از request body می‌خواند و
   چون GET body ندارد، ساختِ endpoint شکست و host اصلاً بالا نیامد (`125f44c`).
2. **Razor Page پیدا نمی‌شد.** صفحه‌ها از طریق *application parts* کشف می‌شوند و
   اجزای پیش‌فرض از `IWebHostEnvironment.ApplicationName` یعنی نامِ assembly ورودی
   ساخته می‌شوند — زیر `dotnet test` آن نام متعلق به test host است، نه
   `Web.Monitoring`. پس `/admin` با بدنه‌ی خالی ۴۰۴ می‌داد در حالی که همه‌ی
   endpointها کار می‌کردند. رفع: `AddApplicationPart(typeof(AdminEndpoints).Assembly)`
   (`ba5dec6`).

نکته‌ای که ارزش نگه‌داشتن دارد: هر دو تستِ «مسیر دو بار match نشود» در حالی **سبز**
می‌شدند که هیچ‌چیز جواب نمی‌داد — ۴۰۴ هم شکایتی ندارد. حالا هر دو موضعِ جواب را
استدلال می‌کنند (صفحه باید ۲۰۰ بدهد؛ API نه ۴۰۴ نه ۴۰۵) و host تست
`UseDeveloperExceptionPage` دارد تا خطا به‌جای اتصالِ بسته، متن بیاید.

## B. باگ‌هایی که در مسیر پیدا شده

- [x] B1. `admin.js`: نام‌های PascalCase در Writing/Compaction در حالی که API camelCase
      می‌فرستد → فیلدها خالی رندر می‌شدند و Save مقدار خالی روی تنظیم سالم می‌نوشت.
      رفع شد + چک رگرسیون.
- [x] B2. `tools/ci-diagnostics.sh`: خطِ بعد از `Error Message:` دور انداخته می‌شد. رفع شد.
- [x] B3. assetهای `wwwroot` هر دو در گیت track شده‌اند (`git ls-files` تأیید کرد)؛ SDK
      پروژه‌ی وب `wwwroot` را خودش منتشر می‌کند، پس چیدنِ آن در csproj لازم نیست.

## C. موارد بازِ از قبل — همه بسته شد

- [x] C1. `ProbeWatchdog` آگاه از backoff شد (`b368848`). واژگانِ «backing off» پیام‌ها را
      داشت ولی عددِ budget نه: واژه‌ی ۶۰ ثانیه با ضریب ۴ بعد از ۳ دقیقه سکوت probe را
      restart می‌کرد، در حالی که probe دارد ۴ دقیقه back-off را تمام می‌کند. بدتر:
      `StopProbeAsync` probe را از state پاک می‌کند، پس شمارنده‌ی خطا هم پاک می‌شد،
      نردبان backoff از نو شروع می‌شد و تارگِتی که خوابیده بود ** تا ابد با interval
      اصلی** دوباره صدا زده می‌شد — دقیقاً همان چیزی که backoff برای جلوگیری از آن است.
      حالا budget همان چیزی را پوشش می‌دهد که probe قول داده: انتظارِ بعد از آخرین خطا،
      و start delay. probe ای که واقعاً مرده همچنان پیدا می‌شود (سکوتش از قولِ خودش
      بزرگ‌تر می‌شود؛ حداکثر سقفِ backoff + یک‌چهارمِ آن).
- [x] C2. regression case برای `WriteAuditAsync(actor, action, null)` اضافه شد
      (`8c01879`): ستون NOT NULL است و null insert را *بعد از* انجامِ تغییر می‌شکست —
      اپراتور می‌شنید رمز عوض نشده، در حالی که عوض شده بود.
- [x] C3. `SelfHealthProbeService` بدون catch — **تغییری لازم نبود**؛ بررسی شد که
      `MonitoredBackgroundService` تنها جای گرفتنِ خطا است (`catch (Exception)` →
      `RecordFailure` + `FaultLog.Report`) و این probe هیچ چیز در دیتابیس نمی‌نویسد که
      ثبتِ شکست جا بماند. `HealthProbeService` catch دارد فقط چون می‌خواهد قبل از
      rethrow یک سطر «unreachable» در جدول health بنویسد. یک catch دوم، همان خطا را
      دو بار گزارش می‌کرد.
- [x] C4. (اضافی) `ConfigStoreTests` از `IDisposable` + `.GetAwaiter().GetResult()` به
      `IAsyncLifetime` + `await` رفت: ۱۵ هشدار `xUnit1031` در هر build رفت و ریسک
      واقعیِ deadlock هم از بین رفت.

## D. پایان کار

- [ ] D1. اجراِ `full` (دو OS + publish) با `gh workflow run build.yml -f full=true`
- [ ] D2. گزارش کوتاه برای صاحب پروژه
