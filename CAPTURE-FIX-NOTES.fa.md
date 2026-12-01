اصلاح آزمایشی Capture برای ScreenTranslator 0.8.0
=================================================

علت
---
OverlayWindow از AllowsTransparency=true استفاده می‌کرد. در WPF این حالت با UpdateLayeredWindow اجرا می‌شود و با SetWindowDisplayAffinity تعارض دارد؛ در نتیجه پنجره ترجمه وارد اسکرین‌شات OCR می‌شود.

تغییرات
-------
1) OverlayWindow به AllowsTransparency=false و WindowChrome با GlassFrameThickness=-1 تغییر کرد.
2) پس از تنظیم اولیه capture affinity، Hook برای WM_STYLECHANGING اضافه شد تا WS_EX_LAYERED و WS_EX_TRANSPARENT حفظ شوند.
3) SetWindowDisplayAffinity خطای Win32 را نیز برای عیب‌یابی ثبت می‌کند.
4) تست --selftest-affinity اصلاح شد تا پنجره آزمایشی از AllowsTransparency=true استفاده نکند و کد خطا را گزارش کند.

وضعیت اعتبارسنجی
-----------------
این بسته سورس است و در محیط فعلی Build ویندوزی انجام نشده است؛ بنابراین هنوز نسخه اجرایی تأییدشده نیست. پس از Build در Windows/GitHub Actions، تست --selftest-affinity باید SetWindowDisplayAffinity=True و result=EXCLUDED (good) نشان دهد. سپس حالت Live را در همان صفحه ثابت آزمایش کنید.
