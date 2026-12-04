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

## کارهای باز

### A. سبز شدن CI — ۵ تست `AdminRouteTests` (بلوکر)

- [x] A1. خواندن PLAN و بررسی وضعیت مخزن
- [x] A2. پیدا کردن دلیل واقعی خطا (ابزار诊断 اصلاح شد؛ خطا بیرون آمد)
- [ ] A3. review فایل‌های درگیر: `AdminRouteTests.cs` در برابر سرویس‌هایی که endpointها می‌خواهند
- [ ] A4. رفع ریشه‌ای و commit
- [ ] A5. سبز شدن `quick` در CI (۲۳۷ تست)

### B. باگ‌هایی که در مسیر پیدا شده

- [x] B1. `admin.js`: نام‌های PascalCase در Writing/Compaction در حالی که API camelCase می‌فرستد
      → فیلدها خالی رندر می‌شدند و Save مقدار خالی روی تنظیم سالم می‌نوشت. رفع شد + چک رگرسیون.
- [x] B2. `tools/ci-diagnostics.sh`: خطِ بعد از `Error Message:` دور انداخته می‌شد. رفع شد.
- [ ] B3. بررسی اینکه assetهای `wwwroot` در گیت track شده‌اند (`git ls-files Web.Monitoring/wwwroot`)

### C. موارد بازِ از قبل (از reviewهای قبلی)

- [ ] C1. `ProbeWatchdog`: پیام اصلاح شده ولی منطقِ آگاه‌بودن از backoff نه
- [ ] C2. `ConfigStoreTests`: یک regression case که `WriteAuditAsync(actor, action, null)` موفق باشد
- [ ] C3. `SelfHealthProbeService`: بدون catch دور `_client.GetAsync`

### D. پایان کار

- [ ] D1. اجراِ کامل CI (`full`) روی شاخه
- [ ] D2. گزارش کوتاه برای صاحب پروژه
