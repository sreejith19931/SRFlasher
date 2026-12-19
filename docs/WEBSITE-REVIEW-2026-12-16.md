# SR Flasher website review — 2026-12-16

Review only. No website or app code was changed, nothing was built, no phone was used, and nothing was committed or pushed.

## Scope and method

- Live page: `https://srflasher.vercel.app/` (read on 2026-12-16, together with its response headers, assets, metadata and links).
- Source: `website/index.html`, `website/assets/*`, `website/sync-version.ps1`.
- Public face: `https://github.com/sreejith19931/SRFlasher`, its README, Releases API and release assets, `CHANGELOG.md`, `.github/workflows/release.yml`, `scripts/build-release.ps1`.
- Also checked: `docs/FLASH-REVIEW-2026-12-16.md`, `README.md` (local working tree), app version, rolling `SRFlasher/bin/Release/Dist` files.
- The review is based on the live HTML/CSS and the source, plus image inspection. It is not a browser pixel test on a phone or an accessibility-audit tool run.
- SplitUp and Myusiq were not reviewed: this workspace has no source or URLs for them (`SplitUp`/`Myusiq` search: 0 matches). They need a separate review with their live URLs and sources.

## Short verdict

The site has a strong voice, a clean look and a fast static base. The biggest problem is not style: **the main Download button is broken**, and the page advertises **v1.3.1, which is not a published GitHub release**. The latest public release is v1.3 and it contains only the old portable ZIP, not `SRFlasher_AllInOne.exe` or `SHA256SUMS.txt`. Every Download button (nav, hero, final CTA) redirects to a missing file and returns 404.

The second big problem is proof. The first screen has no product screenshot, and the screenshots further down are from the v1.0 UI. Real v1.3 screenshots already exist in the repo. Trust information for an unsigned flashing tool (SHA-256, SmartScreen steps, file details) is buried or missing. The changelog is very long and the v1.3.1 entry is generated incorrectly: 18 bullets are cut off because 33 wrapped continuation lines are dropped.

## What works

- **Clear headline and tone.** "Stop typing fastboot commands. Start one-tapping ROMs." says what the tool replaces and what the user gets. The lead sentence names A/B Android devices, local operation and no telemetry.
- **Honest safety voice.** "Real talk — read this once", the EDL 9008 limitation, the hard-brick warning and the "you choose what to flash" line build trust better than most hobby flashing sites.
- **Brand match.** Dark background, red accent, same icon family and the Easy Flow trail match the app's dark/red look.
- **Lightweight base.** One HTML file with inline CSS and JS, system fonts, no external scripts, no web fonts, no cookie banner, no analytics. Total page weight is under about 1 MB. Vercel serves Brotli HTML.
- **Good responsive basics.** `clamp()` headings, 3/2/1-column grids, one-column screenshots below 560 px, a collapsible mobile menu, `prefers-reduced-motion` handling and `lang="en"`.
- **Accessible fundamentals done right.** One `h1`, logical `h2`/`h3` order, real `alt` text on screenshots, native `<details>` FAQ, visible focus stays browser-default, `rel="noopener"` on `_blank` links and a dark `theme-color`.
- **Good README strengths.** Setup requirements, build-from-source steps, unsigned-exe explanation, SHA-256 check instructions, verified-device table, known limits, comparison table against manual fastboot and other tools, and user docs links. Most of this is missing from the website.
- **Honest device claim.** Only POCO F7 (`onyx`) is marked VERIFIED; other A/B devices are marked SHOULD WORK. That is better than overclaiming.
- **FAQ covers the right hard questions.** Free/MIT, SmartScreen, phone support, hard-brick/EDL, telemetry, and wrong settings.
- **Docs exist.** `docs/getting-started.md`, `docs/troubleshooting.md`, `SECURITY.md`, `THIRD-PARTY-NOTICES.md` and `CONTRIBUTING.md` are useful and should be linked from the site.

## What is weak or wrong

### 1. Download is broken and the version is not real (critical)

Checked on 2026-12-16:

- Live hero, nav and final CTA all point to:
  `https://github.com/sreejith19931/SRFlasher/releases/latest/download/SRFlasher_AllInOne.exe`
- That URL returns `302` to `https://github.com/sreejith19931/SRFlasher/releases/download/v1.3/SRFlasher_AllInOne.exe`, then `404 Not Found`.
- GitHub's latest release is **v1.3**, published 2026-12-06. Its only binary asset is `SRFlasher_v1.3_Portable.zip` (7,873,518 bytes, SHA-256 `0f7ff223a4bb7391b888e53c819c87abebcc08344a725a74600386f41c5ef0c1`). There is no `SRFlasher_AllInOne.exe` asset and no `SHA256SUMS.txt`.
- Local tags are only `v1.0`, `v1.1`, `v1.2`, `v1.2.1`, `v1.3`. There is **no v1.3.1 tag or release**, although `SRFlasher/Properties/AssemblyInfo.cs` is `1.3.1`, `CHANGELOG.md` has a `1.3.1` section, and the site says `Latest release: v1.3.1`.
- The newest exe actually exists only locally:
  `SRFlasher/bin/Release/Dist/SRFlasher_AllInOne.exe`
  — 21,348,864 bytes, SHA-256 `6060e4e19b4890b1798c572141a9c662e391602eff9b79c43508a0caad1dda04`, signature `NotSigned` (checked 2026-12-16). A local `SRFlasher_v1.3.1_Portable.zip` (9,586,487 bytes) also exists there.
- The public README has the same broken "Option A" download link. The local README is updated to 602 checks, but GitHub still shows 568 checks because the working tree is not pushed.
- `.github/workflows/release.yml` will attach the exe, the portable zip and `SHA256SUMS.txt` when a matching `v*` tag is pushed. It has not run for v1.3.1 yet.
- Reason: v1.3 was tagged before the single-exe change; v1.3.1 was never published. `website/sync-version.ps1` reads `AssemblyInfo.cs` and `CHANGELOG.md` only — it does not check that a GitHub release exists or that the asset exists.
- Concrete change: publish a proper `v1.3.1` release with `SRFlasher_AllInOne.exe`, `SRFlasher_v1.3.1_Portable.zip`, `SHA256SUMS.txt` and release notes, or roll the site back to v1.3 and offer the ZIP with correct wording. Add a sync/predeploy check that fails when the tag, the exe asset, or the checksum asset is missing. Do not show a version the public release does not have.

### 2. First screen and 5-second value

- **No product screenshot above the fold.** The hero shows only a logo, headline, lead, buttons, version chip and step trail. A visitor cannot see the app before scrolling past the hero and 11 feature cards.
- **The hero logo is the wrong shape for its box.** `website/assets/logo.png` (and the live copy) is 512×640, with the icon plus a faint `FLASHER` wordmark. CSS displays it at 110×110 with `border-radius:24px`, so it is distorted and the faint wordmark is hard to read. Use the square icon (`flasher-icon-256.png` or a 128 px export) at 96–110 px, or export a square hero mark.
- **The headline slightly oversells.** "Start one-tapping ROMs" is not true for all flows: guided root needs one manual patch step on the phone, and installs have plan/confirmation dialogs and recovery prompts. Keep the punchy headline if you like, but support it immediately with a screenshot/video and use "guided" language in the supporting line.
- **Mobile fold risk.** On narrow screens, the 110 px logo, two-line headline, lead, two wrapped CTA buttons, version chip, trail and 120 px top padding push the download button near or below the fold. Shorten the mobile lead or move the trail down.
- **Jargon first.** "fastboot/adb flashing console for A/B Android devices" is clear to ROM users but not to a newcomer. One short supporting sentence ("Flash custom ROMs on Windows without typing fastboot commands") helps without changing the audience.

### 3. Screenshots and copy are stale

- The five site screenshots are identical to `docs/screenshots/*.png` from 2025-11-25/26 and visibly show **FLASH CONSOLE · v1.0**, the old SR logo and the older UI. They are not from the latest build.
- Newer real screenshots exist in `docs/screenshots/fixed/` (dated 2026-12-10): `tour-first-step.png`, `rom-tab-install-default.png`, `additional-files-queue-*.png`, `settings-tool-versions.png`, dialogs, etc. They show v1.3 with the current logo and layout, but the site and README do not use them.
- The site claims "Real screenshots from a real flash session — POCO F7 (onyx), unlocked, OrangeFox on both slots" — true for the old session, but it reads as current. Update them after the latest fixes.
- Feature copy is behind the app:
  - "Rooting, done right" describes the v1.2 root flow; it misses **GUIDED ROOT** (v1.3), four managers (KernelSU Next, BakaSU, Magisk, APatch), manager auto-update and auto-verify.
  - It misses the v1.3.1/unreleased items users would value: restore critical with checksum check, history, profiles, dry-run, snapshot, support report, High Contrast theme, session report CLEAN/DIRTY, Wi-Fi pairing details, STOP update download.
  - It still uses "POST-FLASH" nowhere on the site, good, but screenshots show old "ADDITIONAL FILES" sub-text that was later fixed.
- After the 2026-12-16 fixes (R4 root guide hidden for ROM ZIPs, ADVANCED auto-expand, subtitles/tooltips), the screenshots need another refresh.

### 4. Layout and mobile view

- The section order puts 11 feature cards before screenshots, so proof comes late. The 3-column grid has 11 cards, leaving an uneven last row.
- The hero trail is a nice motif, but below 560 px the six steps plus bars are wider than a 360 px screen and wrap into awkward rows.
- The fixed bottom scroll rail is elegant on desktop, but its steps are `<div>` elements with click handlers only (not keyboard-operable), it covers bottom content on small screens, and its labels disappear below 860 px. The hero trail and rail add visual complexity before a visitor has seen the product.
- The fixed nav has no active-section state and no skip link. `scrollIntoView` works, and section top padding mostly keeps headings clear of the nav, but adding `scroll-margin-top` would be safer.
- The page is a long single column: hero → 11 cards → 5 screenshots → 2 device chips → warning → long changelog → 6 FAQs → final CTA. A shorter, proof-first order would convert better.

### 5. Load speed and images

- Good: inline CSS/JS, no web fonts or third-party requests, Brotli HTML, lazy loading on all screenshots, total page weight roughly 0.75–0.9 MB.
- Weak:
  - Hero logo is a 512×640 PNG around 158–174 KB for a 110 px display slot; use a 128/256 px square asset and `<picture>`/WebP/AVIF if possible.
  - Screenshots are 1938×1038 PNGs, 75–137 KB each; WebP/AVIF at 1280–1600 px wide would cut size and keep Retina sharpness.
  - No `width`/`height` or `aspect-ratio` on screenshot images → layout shift when lazy images load.
  - All images use `Cache-Control: public, max-age=0, must-revalidate` on Vercel. Fingerprint asset names or set a long cache header in `vercel.json` for `/assets/*`.
  - `.rv` elements start at `opacity:0` and only become visible through JS. With JS disabled or an observer error, most of the page is invisible. This is both a resilience and accessibility problem. Add a `no-js` / `<noscript>` fallback, or only hide when a `js` class is present.
  - Decorative blur glows and fixed backdrop filters are cheap enough on desktop but add paint cost on low-end mobile; keep `reduce-motion` handling and consider removing `backdrop-filter` on small screens.

### 6. Text and tone

- Strong, direct and honest overall: "Stop typing fastboot commands", "The plan, up front", "Real talk", "Ready when you are" all fit the product.
- Claims to tighten:
  - **"100% local, no telemetry"** and FAQ **"The only network call is an optional daily check of the public GitHub releases API"** are not exact. The app can also download manager APKs (`GET MANAGER APP`) and update files when the user asks, and the in-app update downloader uses GitHub. Say: "Flashing, logs and backups stay on your PC. No accounts, no analytics, no telemetry. The app contacts GitHub only when you check for updates or ask it to download a manager or update."
  - The site itself has no cookies, analytics or external scripts; if you want full transparency, say that too and note that the host (Vercel) keeps standard request logs.
  - "Start one-tapping ROMs" — see above; keep or soften with real proof.
  - "Every release, honestly labelled" sits next to a malformed generated block with `Generated from CHANGELOG.md` as its date. Fix the block or change the line.
  - "Flashing is at your own risk. The app accepts no responsibility for hardware damage" — link the MIT license/no-warranty line so the legal statement is clear.
- Consistency: `fastboot/adb` vs `fastboot/ADB`, "labelled" (UK) vs "license" (US), `v1.3` vs `CHANGELOG`'s `1.3.0`, `v1.3.1` vs public `v1.3`. Pick one version style and one spelling (US or UK) and use it everywhere.
- Eleven emoji icons are friendly but inconsistent across Windows/Android fonts; they also get read aloud by screen readers unless marked `aria-hidden`. A small inline SVG icon set would look more polished and more "app".
- The tone works. Do not flatten it into generic SaaS copy. Keep the honesty and the short sentences.

### 7. Calls to action and download flow

- All three primary CTAs (nav, hero, final) go to the same 404 URL. There is no working secondary link to Releases or to the actual current asset.
- One CTA says `⬇ Download — one exe, no install`; another says `⬇ Download free — one exe`. They are consistent enough, but neither states version, file size, date or that the file is unsigned.
- No download/trust block:
  - missing file size and build date,
  - missing `SHA256SUMS.txt` link,
  - missing `certutil -hashfile SRFlasher_AllInOne.exe SHA256` instruction,
  - missing "More info → Run anyway" SmartScreen steps next to the button,
  - missing requirements list (Windows 10/11 x64, .NET 4.8 built in, unlocked bootloader, USB debugging, data cable, 60% battery, no admin rights).
- The README promises `SHA256SUMS.txt` with each release, but the current public release does not have it. The next tagged release will, per the workflow. Keep the promise only after publishing it.
- GitHub "latest" uses the latest non-draft, non-prerelease release. If an old release is newer than a new tag or vice versa, the stable permalink follows the wrong asset. Pin the website's release check to the same tag as the published assets, or use a script that validates both.

### 8. Release version and changelog

- Version chip says **v1.3.1**; GitHub's latest is **v1.3**; there is no v1.3.1 tag/release; the main download asset does not exist. This is the most visible credibility problem after the broken link.
- `website/sync-version.ps1` generates the newest changelog entry from `CHANGELOG.md` but:
  - drops 33 continuation lines of the 18 wrapped v1.3.1 bullets, so most bullets end mid-sentence (for example "ILRepack merges every managed dll into SRFlasher.exe," and "one-time notice when the exe detects");
  - leaves raw Markdown backticks such as `` `.tgz` ``, `` `init_boot` `` and `` `--set-active` `` visible;
  - prints `Generated from CHANGELOG.md` where a date should be;
  - only converts `**bold**`, not inline code or links;
  - does not verify the release state.
- Older entries are hand-written and show only "Dec 2026"/"Nov 2026" even though the real dates are 2026-12-06 (v1.3), 2026-12-03 (v1.2.1), 2026-11-28 (v1.2), 2026-11-26 (v1.1), 2026-11-25 (v1.0). The `v1.3` heading doesn't match `1.3.0` in `CHANGELOG.md`.
- The whole changelog is a wall of text (18 bullets for v1.3.1 alone, plus older releases). On mobile it is several screens long, all expanded. Put 3–5 highlights for the newest release on the page, collapse older releases with `<details>`, add exact dates and "Full changelog on GitHub" links, and drop the debug-looking date line.
- The unreleased audit work in `CHANGELOG.md` (High Contrast theme, History, Profiles, dry-run, snapshot, support report, etc.) is not on the site at all. That is fine while unreleased, but decide whether the site describes the released version or the next one and keep it consistent.

### 9. FAQ

Good coverage: free/MIT, SmartScreen, device support, hard-brick/EDL, telemetry, wrong settings. Gaps and fixes:

- Add "What do I need before I start?" (requirements list above and link to `docs/getting-started.md`).
- Add "How do I install or upgrade?" (single exe, replace the old file; no installer; old-layout cleanup nudge).
- Add "Is the exe unsigned? How do I check it?" with `SHA256SUMS.txt`, `certutil`, and SmartScreen steps. Link the FAQ answer to the download/verify block.
- Add "Which files work?" (`payload.bin` OTA `.zip`, `.tar.gz`/`.tgz` fastboot packages, `.img`, sideload/update ZIPs, root-manager patched images).
- Add "Where are my logs and backups, and how do I uninstall?" (`%APPDATA%\SRFlasher\Logs`, `Documents\SRFlasher\Backups`, portable exe; removing the folder is enough).
- Add "Does it work on locked bootloaders / other chipsets / Linux or macOS?" (unlocked bootloader, A/B fastboot/adb focus, Windows 10/11 only; EDL/9008 and Odin/Download-mode phones are not supported).
- Add "How do I report a device or a bug?" linking the issue templates (`device_report.md`, bug report), `docs/troubleshooting.md` and `SECURITY.md`.
- Link `THIRD-PARTY-NOTICES.md` instead of only naming it.
- Correct the "only network call" line and the slightly broad SmartScreen wording ("unknown publisher until enough installs build reputation" — unsigned files keep an unknown publisher; reputation may reduce warnings over time, but it is not a guarantee).
- Open the first FAQ item by default or make the questions linkable (`id`) so search/support can point to an answer.

### 10. SmartScreen and unsigned exe

- Good: the FAQ explains that the exe is unsigned, why (no certificate), that SmartScreen shows unknown publisher, and that the source is open to build yourself. The README has a strong unsigned section with `More info → Run anyway` and hash checking.
- Weak on the site: this is buried in a closed FAQ near the bottom. For a flashing tool that writes partitions, trust must be visible before the click. Add a clear "Unsigned — read this first" callout beside every main download block or a compact repeat under the hero CTA: SmartScreen steps, SHA-256 command, link to checksums, size/date, and "keep it unsigned by design" note. Sreejith prefers unsigned; do not push signing — make unsigned safe and easy to verify.
- The FAQ mentions antivirus warnings but does not tell the user what to do beyond "build it yourself". Add: verify SHA-256, download only from this site/GitHub Releases, and report a false positive if needed.

### 11. SHA-256 checks

- Missing from the website entirely: no hash text, no `SHA256SUMS.txt` link, no `certutil` command, no verification steps. The README has them; the public latest release v1.3 has no `SHA256SUMS.txt` asset yet; the release workflow will add it on the next tag.
- Concrete change: show the current release's SHA-256 in the download block, link `https://github.com/sreejith19931/SRFlasher/releases/latest/download/SHA256SUMS.txt` (only after it exists), show `certutil -hashfile SRFlasher_AllInOne.exe SHA256`, and explain "a hash proves the file, not the builder — there is no signature". Keep the two hashes (exe and ZIP) available if the ZIP is offered.

### 12. Device support claim

- Honest: "POCO F7 (onyx) VERIFIED" and "Other A/B devices SHOULD WORK". But:
  - both statuses use the same green colour (`.dev-chip .st { color: var(--green) }`), so "SHOULD WORK" looks as strong as "VERIFIED"; give SHOULD WORK an amber/muted style;
  - "Open an issue with your result" is plain text, not a link; link the issue page / `device_report.md` template;
  - add what "verified" means (full dirty flash, recovery handoff, sideload and root on POCO F7, by sreejith) and that verification covers the released version at the time of the test;
  - add known limits in the same area: EDL 9008 not flashable, `fastboot fetch` unsupported on some devices (falls back to in-recovery `dd`), Windows only, A/B fastboot/adb focus;
  - say plainly that today's 2026-12-16 fix pass is not in any public release and not phone-verified yet (see next section).
- Do not add unverified devices just to look bigger; one honest VERIFIED entry is stronger than a fake list.

### 13. Privacy and no-telemetry claims

- The site itself is clean: no external scripts/fonts, no analytics, no cookies, no third-party CDNs. That is a real privacy advantage; state it in the footer or FAQ.
- App copy needs precision:
  - "100% local, no telemetry" → "Flashing, logs and backups stay on your PC. No accounts, no analytics, no telemetry."
  - FAQ "only network call is an optional daily check" → mention optional daily GitHub release check and user-requested GitHub downloads (manager APK, app update). `GET MANAGER APP` explicitly fetches official APKs from GitHub; the in-app update downloader fetches the exe/ZIP; both are user actions, not telemetry.
  - If this is the public privacy statement, say Vercel hosting keeps standard request logs; no cookies or analytics are used by the site.

### 14. Share cards, SEO and structured data

- Head has only charset, viewport, description, theme-color, title and icon links. Missing:
  - `canonical` (`https://srflasher.vercel.app/`),
  - Open Graph (`og:type`, `og:url`, `og:title`, `og:description`, `og:image`, `og:image:width/height/alt`, `og:site_name`, `og:locale`),
  - Twitter card (`twitter:card=summary_large_image`, title, description, image),
  - JSON-LD `SoftwareApplication` (`name`, `operatingSystem: Windows 10/11`, `applicationCategory`, `softwareVersion`, `license: MIT`, `offers.price: 0`, `downloadUrl`),
  - author/publisher and last-updated info.
- A ready-made social image already exists at `brand/flasher/png/flasher-social-1200x630.png` (uncommitted), but the site does not use it. Telegram/Discord/Reddit/WhatsApp previews currently get no card image, only a bare title/description. Add the image to `website/assets/` and reference it with an absolute URL. GitHub's repo page uses an auto-generated OpenGraph image; set the repository Social preview to the same 1200×630 image for consistency.
- Title (~57 chars) and meta description (~154 chars) are good; keep them, and update the description when the one-exe flow is fixed.

### 15. Sitemap, robots, favicon and headers

- `https://srflasher.vercel.app/robots.txt` → 404.
- `https://srflasher.vercel.app/sitemap.xml` → 404.
- `https://srflasher.vercel.app/favicon.ico` → 404. Only a 256 px PNG `<link rel="icon">` and `apple-touch-icon` exist, and the apple touch icon is 256 px instead of 180 px.
- No web app manifest (`manifest.webmanifest`) and no `theme-color` media queries.
- Only HSTS is set by the host; no CSP, `X-Content-Type-Options`, `Referrer-Policy` or `Permissions-Policy` response headers. Add a small `vercel.json` with headers and long-lived cache rules for `/assets/*` (the current assets return `Cache-Control: public, max-age=0, must-revalidate`).
- Quick files: `robots.txt` (allow all, `Sitemap: https://srflasher.vercel.app/sitemap.xml`), `sitemap.xml` (single URL, `lastmod`), `favicon.ico` (16/32/48), `.ico`/PNG fallbacks, 180 px `apple-touch-icon`, 192/512 manifest icons.

### 16. Accessibility

Strong points: semantic sections, one `h1`, real `alt` text, native `<details>`, reduced-motion CSS/JS, responsive layout, good body text contrast.

Issues to fix:

- **Content hidden without JS.** `.rv{opacity:0}` depends on IntersectionObserver; if JS is off or fails, almost all content stays invisible. Add a `<noscript>` override and/or start visible and hide only after JS marks the document.
- **Mobile nav accessibility.** `#menuBtn` has `aria-label="Menu"` but no `aria-expanded`, no `aria-controls="navlinks"`, no Escape-close handling; without JS, mobile navigation is unreachable. Add the ARIA state updates and a `<noscript>` fallback.
- **Scroll rail is not keyboard-operable.** Rail steps are clickable `<div>`s with no `role="button"`, `tabindex`, or Enter/Space handling. Make them real `<button>` elements, add `aria-current="true"` for the active section, and hide decorative dots from assistive tech if the labels are visible. #rail also has an `aria-label` on a plain div without a role.
- **Contrast on small red text.** `#e0244a` on `#0d1017` is about 4.1:1; the 11.5 px kicker on its blended red-soft background is about 3.7:1. That fails WCAG AA for small text (4.5:1). Use a lighter red for text on dark (for example `#ff5c7a`-style) while keeping `#e0244a` for button fills/borders. White on the red button is about 4.65:1, which passes AA but is close; check it after any color tweak.
- **Touch targets.** The mobile menu button is roughly icon-sized; rail dots are 22–24 px; give them at least 44×44 px hit areas.
- **Focus styles.** No custom `:focus-visible`; browser default outline may be clipped or inconsistent on rounded buttons and dark panels. Add a clear 2 px accent outline with offset on links, buttons, summaries, menu and rail controls.
- **Decorative emoji.** Emoji in card icons, device chips and buttons are read by screen readers (for example "🎯", "📱", "⬇"). Wrap decorative icons with `aria-hidden="true"` or replace with inline SVGs; keep real text in links.
- **Images.** Add `width`/`height` (or CSS `aspect-ratio`) to screenshot and logo images to stop layout shift; mark decorative logo in footer `alt=""` (already done) and keep meaningful alts.
- **Skip link.** Add a visible-on-focus "Skip to content" link before the nav.
- **New tabs.** `target="_blank"` links have `rel="noopener"` (good); add a visually hidden "(opens in a new tab)" hint where useful.
- **Reduced motion** is handled well; keep it after the revamp.

### 17. Language: English only vs German

- Site is English only (`lang="en"`), which is right for a global GitHub/Android audience. English copy is clear and consistent enough for the target user.
- If Sreejith wants a German audience, do a real secondary page (`/de/`) with short, human-written copy and `hreflang` links plus a simple EN/DE switch. Do not use an auto-translate widget; it breaks technical terms (`fastboot`, `payload.bin`, `sideload`, `slot`, `vbmeta`). A concise German summary of the first screen, features, safety and FAQ may be enough at first.
- Low priority unless German traffic is a goal. Keep English as the primary canonical page.
- Also standardize US/UK spelling in the English copy (the page uses "labelled" but "license"; the repo mixes "authorized"/"authorised").

### 18. Dark mode and theme

- The site is dark-only, matching the app's default look and brand. It does not offer the app's Light/High Contrast/Auto themes, and `meta theme-color` is always `#0d1017`.
- Dark-only is acceptable for a developer tool if the contrast issues above are fixed. If you want parity with the app, add a small Auto/Light/Dark toggle or at least `prefers-color-scheme: light` variables (light background, darker red for text, adjusted screenshots border). Do not add a half-finished light mode; keep brand contrast and test screenshots in both.
- `theme-color` should use media queries if a light mode is added.

### 19. Social proof

- There is no social proof: no GitHub stars signal, no user quotes, no verified-device count beyond one chip, no CI/test proof, no download history. For early-stage OSS this is normal, and fake testimonials would hurt the honest tone.
- Add **evidence-based** trust instead of marketing proof:
  - "POCO F7 (onyx) — verified end-to-end by sreejith" with what was tested;
  - "602 offline checks" once the local README/working tree is pushed (public repo currently shows 568);
  - a CI status badge/link to GitHub Actions once workflows are public and green;
  - a "Built in the open" strip with links to source, issues, device reports, releases, security policy and contributing guide;
  - an author line: who builds it, where the device reports go, maybe a Telegram/community link if one exists.
- Do not show download counts until they are meaningful; the latest release currently has 4 downloads for the ZIP per the GitHub API, which would weaken trust rather than help.

### 20. 2026-12-16 fix pass and pending phone checks

From `docs/FLASH-REVIEW-2026-12-16.md`:

- All 14 review items are fixed in code (R1–R5, I1–I5, P1–P4), offline tests `602 passed, 0 failed`, Release build and merged exe `--selftest` passed, and the unsigned Release exe was built and started.
- Still needs a phone: **R1** sideload while already in sideload, **R2** standalone ROM update with slot/build/report confirmation, **R3** sideload failure/Unauthorized on-screen path, **R5** target lock with a second adb device during reboot, **I1** log noise during recovery/sideload wait, **I3** recovery-installer ZIP wording. Still needs visual checks: **R4**, **P1–P3**.
- None of these 14 fixes is in the public repo or any release yet (working tree only, not committed/pushed). The website's `v1.3.1` changelog does not list them. The site must not describe the new sideload/update paths as hardware-verified until those checks pass; the verified-device claim should stay at POCO F7 for the tested release.
- After publishing, update the site changelog with the fix list, refresh the screenshots that show the ADDITIONAL FILES/R4/P1–P4 changes, and update README/test count (602) in the same public commit. Until then, the public site and repo drift from the local working tree.

## Ranked improvements

### High priority

| # | Improvement | Reason | Concrete change |
|---|---|---|---|
| H1 | Fix the download and version truth | Every Download CTA is 404; site says v1.3.1 but only v1.3 exists, with no exe/checksums | Publish `v1.3.1` with exe, zip, `SHA256SUMS.txt` and notes; or switch the site to v1.3 + ZIP wording. Add a release/asset check to `sync-version.ps1`/deploy. Make all CTAs point to a verified URL. |
| H2 | Add a download/trust block near the CTA | Unsigned flashing exe needs hash + SmartScreen info before download, not only in FAQ | In the hero and final CTA area: version, date, size, `Unsigned — how to verify`, `SHA256SUMS.txt`, `certutil` command, `More info → Run anyway`, requirements list. |
| H3 | Put a real current screenshot above the fold | The first screen has no app image; proof arrives too late | Two-column desktop hero (copy left, current app screenshot right); single-column mobile with screenshot immediately after CTA. Use a new v1.3.1+ capture with the new logo and real plan/session UI. |
| H4 | Replace the v1.0 screenshots and feature copy | Visible "FLASH CONSOLE · v1.0" and old root copy undermine the latest-release claim; new shots already exist in `docs/screenshots/fixed/` | Copy/screenshot the v1.3.1 build (after pending visual checks) into `website/assets/`. Add GUIDED ROOT, four managers, auto-verify, restore/checksum, tour, STEPS/COPY REPORT, Wi-Fi and History/Profiles if released. Update README images from the same set. |
| H5 | Fix the changelog generation and length | Generated entry drops 33 continuation lines, leaves raw backticks, fakes the date, and reads as a wall of text | Fix `sync-version.ps1` to join wrapped lines, convert inline code/links, use the real date, and fail on missing release; collapse older releases in `<details>`, show top 3–5 highlights, link to the GitHub tag/changelog. |
| H6 | Add missing social/SEO/share metadata | Link previews have no image; search basics are absent; `robots.txt`/`sitemap.xml` 404 | Add canonical, OG/Twitter tags with absolute URLs to `brand/flasher/png/flasher-social-1200x630.png` copied to `website/assets/`, JSON-LD SoftwareApplication, `robots.txt`, `sitemap.xml`; set GitHub repo social preview to the same image. |
| H7 | Correct privacy and telemetry wording | "100% local" and "only network call" conflict with optional GitHub checks and manager/update downloads | Use the precise wording: local flashing/logs/backups, no accounts/analytics/telemetry; network only on user-requested update check, manager download or app update. Add site privacy line (no cookies/analytics; Vercel basic logs). |
| H8 | Fix accessibility blockers and no-JS behavior | Without JS nearly all content is invisible; mobile menu/rail not keyboard accessible; small red text fails contrast | Add no-JS fallback (`<noscript>` or visible-by-default), skip link, `aria-expanded`/`aria-controls`, real buttons for rail steps with `aria-current`, `focus-visible` styles, AA contrast red for small text, larger touch targets, `aria-hidden` on decorative emoji. |
| H9 | Refresh the public README/release links in the same pass | Public README still shows 568 checks and the same broken exe link; local work is uncommitted | Once phone checks pass, commit/push the 14 fixes and brand/website updates, update README count to 602, verify its download link, and update repo description/social preview. |
| H10 | Make device support honest and actionable | "SHOULD WORK" is green like "VERIFIED"; "Open an issue" is not linked; requirements/limits are missing | Style SHOULD WORK in amber/muted, link the device report template and issues, state verified scope (POCO F7, what was tested), list requirements and known limits (EDL, `fastboot fetch`, Windows only). |

### Medium priority

| # | Improvement | Reason | Concrete change |
|---|---|---|---|
| M1 | Reorder sections to proof-first | 11 feature cards come before screenshots; scrolling is long | Order: hero with screenshot → trust/download strip → 3-step proof/gallery → 6 grouped features → download/verify → devices/requirements → safety → collapsed changelog → FAQ → final CTA. |
| M2 | Condense 11 cards into 6 outcome groups | Uneven last row and feature dump; hard to scan in 5 seconds | Groups: Flash, Safety/plan, Recovery & rescue, Root/Guided Root, Extras/logs/report, Device/desktop. Keep "what it cannot do" visible. |
| M3 | Fix the mobile hero and trail | Trail wraps awkwardly under 560 px; CTA can fall below the fold | Shrink mobile logo, shorten mobile lead, put CTA before trail or hide trail on narrow screens; reduce hero top padding on mobile; make trail a proper wrapping/stacked list with no orphan bars. |
| M4 | Optimize images and cache | Large PNG hero, 1938 px screenshots, no dimensions, max-age=0 on assets | Use square 128/256 logo, WebP/AVIF screenshots around 1280–1600 px, `width`/`height`/`aspect-ratio`, `decoding="async"`, immutable cache headers for `/assets/*` via `vercel.json`. |
| M5 | Expand the FAQ to the real support list | Users need install/upgrade, formats, logs/backups, requirements, source build, report paths | Add the missing questions from §9, link docs/templates/notices, open first item or add answer anchors; fix the network wording. |
| M6 | Add requirements and "before you start" block | Requirements are in README only; first-timers can fail before using the app | Add a compact checklist: Windows 10/11 x64, .NET 4.8 built in, unlocked bootloader, USB debugging, data cable, 60% battery, no admin, Windows only. |
| M7 | Add favicon set and manifest | `favicon.ico` 404; only a 256 PNG; Apple touch icon is the wrong size; no manifest | Add `favicon.ico`, 16/32 PNGs, 180 apple touch, 192/512/maskable icons, `manifest.webmanifest`; keep `theme-color`. |
| M8 | Fix the hero logo crop/distortion | 512×640 image forced into 110×110 square; faint wordmark is unreadable | Use a square icon at 110 px (or export a clean 512×512 hero mark); keep the wordmark as HTML text, not baked into a faint image. |
| M9 | Improve the device-support section style and copy | Same green status for verified and unverified; no link to report | See H10; also add a line "This list grows from reports, not guesses" with a real button/link. |
| M10 | Fix security headers and asset caching | Only HSTS is present; assets revalidate every load | Add `vercel.json` with CSP for the inline script/style (or extract them), `X-Content-Type-Options: nosniff`, `Referrer-Policy`, `Permissions-Policy`, and `/assets/*` cache headers. |
| M11 | Fix scroll rail/navigation details | Rail hides labels on mobile and covers content; nav has no active state/skip link | Keep the rail if it fits the brand, but make it keyboard-operable, add `scroll-margin-top`, add skip link and active nav state; consider hiding rail on small screens. |
| M12 | Standardize version and date naming | `v1.3` vs `1.3.0`; "Dec 2026" vs exact dates; "labelled/license" mixed | Use `v1.3.1` everywhere once published, exact ISO or "6 Dec 2026" dates in release notes, one spelling style; add "Last updated" in footer. |
| M13 | Add real evidence-based trust strip | No social proof; unsigned exe needs credibility | Strip with: Verified on POCO F7 (onyx) · Open source (MIT) · 602 offline checks (once public) · No install · No telemetry · Link to source/CI. |
| M14 | Link the docs from the site | `getting-started.md`, `troubleshooting.md`, `SECURITY.md`, `CONTRIBUTING.md`, notices exist but are not linked | Add footer/docs links and link them from FAQ/safety; use them instead of duplicating long text. |

### Low priority

| # | Improvement | Reason | Concrete change |
|---|---|---|---|
| L1 | Add optional light/auto theme | Site is dark-only while app offers 4 themes; outdoor readability | Add CSS variables for a light scheme behind `prefers-color-scheme` and/or a small Auto/Light/Dark switch; adjust contrast and image borders; update `theme-color`. |
| L2 | Add optional German version | Audience may include German speakers; English is fine globally | Human-written `/de/` summary or full page with `hreflang`, simple EN/DE switch, keep technical terms unchanged. |
| L3 | Replace emoji icons with inline SVG icons | Emoji look different per OS and are read aloud | Small 16–20 px SVG set for 6 feature groups and buttons; keep emoji only if intentional and hidden from AT. |
| L4 | Add subtle micro-interactions without cost | Current hover lift is fine; can improve discoverability | Keep hover/focus states; add copy-to-clipboard on the `certutil` command; avoid heavy blur/parallax. |
| L5 | Add a copyable `certutil` snippet | Users need an easy way to check the hash | One-line code block with a Copy button and the exact expected hash, synced from the release file. |
| L6 | Add "last updated" and release date to footer | Helps users judge freshness of an unsigned binary | Footer: `Last updated: 2026-12-16 · Latest release: vX (date)` synced from release data. |
| L7 | Add a small "verified session" caption to screenshots | "Real screenshots" claim needs date/version context | Caption: `POCO F7 (onyx) · OrangeFox · SR Flasher vX · Dec 2026`. |
| L8 | Open the first FAQ or show key answers inline | Closed accordions hide the SmartScreen answer | Open the unsigned/SmartScreen and device-support questions by default, or move them into the download/support sections. |
| L9 | Trim repetition in the hero | "one exe, no install", "no telemetry", "free" repeat in chip, lead and CTA | One clean line each: version/OS/size in chip, "no install, no telemetry" once, CTA "Download vX for Windows". |
| L10 | Add skip-to-content link | Keyboard users must tab through nav on every page load | `<a class="skip" href="#main">Skip to content</a>` and `id="main"` on the main content wrapper. |
| L11 | Add reduced-motion for glows/blur | `prefers-reduced-motion` stops animations, but static blur layers remain | Disable/lighten large blurred glows under reduced motion or small screens. |
| L12 | Add GitHub Actions/CI link and issue templates link | Shows open-source health and gives users a path to report | Link `issues/new/choose` and Actions; mention `device_report.md`; add an "Open an issue" button in device support. |

## Revamp proposal: the "proof-first release page"

### Main idea

Turn the page from a long feature brochure into a **proof-first release page** for one action: **download a verified, current exe with confidence**. A visitor should learn three things in five seconds: what it is, what it looks like on a real phone/PC, and how to download and verify the file. Everything else (features, device list, safety, changelog, FAQ) supports that.

The voice stays the same: direct, honest, a little bold. The layout becomes tighter and the data comes from the real release, not from a local version string.

### New layout and content, top to bottom

1. **Nav (sticky, slim)**
   - Left: square icon + `SR Flasher`.
   - Links: `Proof`, `Features`, `Download`, `Devices`, `FAQ`.
   - Right: `GitHub` ghost link + `Download v1.3.1` red button (version shown only if the release check passes).
   - Mobile: proper menu button with `aria-expanded` and `aria-controls`; `Download` stays visible as a small button if space allows.

2. **Hero — two columns on desktop, stacked on mobile**
   - Eyebrow: `FREE & OPEN SOURCE · WINDOWS 10/11 · MIT`
   - Headline: keep `Stop typing fastboot commands.` (as the strong line); supporting line: `Start flashing A/B ROMs with a guided plan.` Or keep the original second line if supported by a real screenshot and a "guided" tagline. Avoid claiming every flow is one tap.
   - Lead: `SR Flasher is a Windows desktop app for A/B Android devices. Flash payload ROMs, custom recovery and root images with a stated plan, real progress across reboots, and every command logged. Flashing and logs stay on your PC. No accounts, no analytics.`
   - CTAs: primary `Download vX for Windows` + secondary `View on GitHub`; tiny line under: `vX · Windows 10/11 x64 · ~20 MB · Unsigned — verify SHA-256`.
   - Right side: a real current screenshot of the FLASH ROM plan screen in a clean frame (no browser mockup). On mobile, place it directly under the CTA; do not hide it below five sections.
   - Small trust bullets under the hero: `Verified on POCO F7 (onyx)` · `adb + fastboot + payload-dumper-go inside` · `No installer`.
   - Move/remove the hero trail on mobile; on desktop, keep a compact `CONNECT · MODE · FILE · FLASH · EXTRAS · FINISH` strip *under* the screenshot or drop it from the first screen.

3. **Trust / download strip (immediately after hero)**
   - One band with: `Latest release vX (date) · 21 MB · Unsigned by design`
   - `SHA-256: <short hash> · SHA256SUMS.txt` (link)
   - `How to verify`: one line `certutil -hashfile SRFlasher_AllInOne.exe SHA256` + Copy button.
   - `Windows says "unknown publisher"? More info → Run anyway. Read why.` (link to FAQ anchor)
   - `Portable ZIP` secondary link and `All releases` link.

4. **See it work (proof section)**
   - Heading: `See it before you trust it` (keep this line; it works).
   - 3-step strip with current screenshots:
     1. `THE PLAN` — what gets written, data kept or wiped.
     2. `GUIDED INSTALL` — boot chain → recovery → sideload → extras → first boot.
     3. `VERIFIED RESULT` — slot, build and report after boot.
   - Each step has one current screenshot or one short 5–15 s muted-loop video/GIF; use `<details>` or a simple tab gallery for the other tabs (Additional Files, Device, Logs, Settings, Tour) with updated v1.3.1 screenshots. Captions include device and version, e.g. `POCO F7 (onyx) · OrangeFox · SR Flasher vX · Dec 2026`.

5. **What it does — 3×2 card grid (6 cards, not 11)**
   - **Flash ROMs** — payload `.zip` with `payload.bin`, `.tar.gz`/`.tgz`, loose images, clean/dirty choice, vbmeta in advanced mode.
   - **Safety first** — THE PLAN, anti-rollback consent, locked-bootloader refusal, low-battery gate, both-slot guard.
   - **A/B recovery & rescue** — both-slot custom recovery, pre-repair backup, slot switch, FRP/metadata/misc erase, fastbootd, honest EDL limit.
   - **Root with GUIDED ROOT** — four managers (KernelSU Next, BakaSU, Magisk, APatch), stock boot-chain backup, auto-verify; one manual patch step on the phone.
   - **Extras & rescue details** — sideload update ZIPs, backups with SHA-256 sidecars and restore, critical-partition backup.
   - **Desktop quality** — Dark/Light/OLED/Auto/High Contrast, reduced motion, device dashboard, Wi-Fi connect, logs with STEPS filter, COPY REPORT, history, profiles, dry-run/snapshot (only if released).
   - Under the cards, a small `Known limits` box: Windows only; unlocked bootloader required; EDL 9008 not supported; `fastboot fetch` varies by device. This keeps honesty without a wall of caveats.

6. **Download & verify (repeat CTA before changelog)**
   - Big primary button + `Portable ZIP` + `Release notes on GitHub`.
   - Requirements checklist beside it (Windows 10/11 x64, .NET 4.8 built in, unlocked bootloader, USB debugging, data cable, ≥60% battery, no admin rights).
   - "Unsigned by design" card with SmartScreen 3 steps, `certutil` block, checksum link, file size/date, and a `Build from source` link.
   - Legal line: `Flashing is at your own risk. MIT license; no warranty.`

7. **Device support**
   - One clear table/card:
     - `POCO F7 (onyx)` — **VERIFIED** — what was tested (full dirty flash, recovery handoff, sideload, root) and by whom.
     - `Other A/B devices` — **SHOULD WORK** — amber, not green; same fastboot/adb pipeline; report your result.
   - Buttons: `Report a device` (device_report issue template) and `Read troubleshooting`.
   - Keep "verified means a real device was flashed and restored; the list grows from reports, not guesses."

8. **Safety box**
   - Keep the four "Real talk" bullets, add links to `docs/getting-started.md` and `docs/troubleshooting.md`, and state what the app does to prevent bricks. Do not hide it at the bottom; this can sit before the changelog or beside device support.

9. **Changelog — short and expandable**
   - Heading: `Changelog` / `What changed in vX` (latest release only, 4–6 key bullets, exact date, link to GitHub tag).
   - `<details>` blocks for previous releases with dates; `Full changelog on GitHub` link.
   - Remove `Generated from CHANGELOG.md`, raw backticks and truncated lines. If the sync script stays, fix wrapping/inline code/date and run it only after release-check passes.
   - Optional: tag chips (`Safety`, `Root`, `Recovery`, `Desktop`) for scanning.

10. **FAQ — 10–12 questions**
    - Keep the best six; add: requirements, install/upgrade/uninstall, supported files, unsigned/SHA/SmartScreen (with anchor to verify block), logs/backups paths, Linux/macOS/EDL/other chipsets, report bug/device, build from source.
    - Open the first one (SmartScreen/unsigned or requirements) by default; add `id`s for deep links.

11. **Final CTA and footer**
    - `Ready when you are.` + `Download vX for Windows` + `Report a bug / request a feature`.
    - Footer links: GitHub, Releases, Issues, Getting started, Troubleshooting, Security, Contributing, Third-party notices, MIT license, Privacy note (no cookies/analytics; Vercel logs), `Last updated: date`.
    - Small language switch (`EN` / optional `DE`) and optional theme switch here, not in the main CTA path.

### Visual and technical direction

- **Keep:** dark navy/charcoal, red accent `#e0244a`, Segoe UI/system font, rounded 14 px cards, honest voice, readable line length.
- **Change:** use the square new logo consistently; replace old v1.0 screenshots with current UI; use 6 SVG icons instead of 11 emoji; show a real app screenshot on the first screen; replace the 11-card dump and long changelog with the structure above; use a lighter red (`#ff5c7a`-style) for small red text on dark for contrast.
- **Data pipeline:** make the release the single source of truth. `sync-version.ps1` (or a small prebuild script) reads the published GitHub release/tag, verifies `SRFlasher_AllInOne.exe`, `SRFlasher_vX_Portable.zip`, `SHA256SUMS.txt` exist, updates the version chip, date, size, hash, download links, changelog block and sitemap `lastmod`; fails if any asset is missing. Deploy the site only after a successful release (or run the sync in the release workflow). Never show a version from `AssemblyInfo` alone.
- **Testing before publishing:** after the pending phone checks (R1, R2, R3, R5, I1, I3) and visual checks (R4, P1–P3), regenerate the screenshots, update README (602 checks), commit/push the 14 fixes and brand/website assets together, then publish the release and let the site sync.
- **Accessibility/SEO baseline:** semantic landmarks (`header`, `main`, `footer`, labelled `nav`), skip link, keyboard-operable menu/rail, visible focus, `aria-expanded`, alt text, `aria-hidden` decorative emoji, no-JS fallback, AA contrast, 44 px touch targets; canonical, OG/Twitter tags, JSON-LD, `robots.txt`, `sitemap.xml`, favicon set, manifest; optional light theme and `/de/` page later.
- **Performance budget:** target under ~400 KB initial view (current ~0.75–0.9 MB): hero WebP/AVIF under 80 KB, screenshots at 1280–1600 px WebP/AVIF lazy-loaded with dimensions, immutable caching for assets, no external fonts/scripts.

## Obvious quick fixes (short list)

1. **Fix the download link:** publish `v1.3.1` with `SRFlasher_AllInOne.exe`, the ZIP and `SHA256SUMS.txt`, or temporarily point the buttons to a real asset and change the version text. Verify every Download link returns 200.
2. **Fix the version claim:** either publish the v1.3.1 tag/release or change the chip to the real latest release (`v1.3`, 2026-12-06). Add a release-check to `sync-version.ps1`/deploy.
3. **Fix the generated changelog:** join wrapped lines, render inline code, show the real date (not `Generated from CHANGELOG.md`), remove truncation; collapse older releases.
4. **Add checksum + SmartScreen block near the download button:** file size/date, `SHA256SUMS.txt`, `certutil` command, `More info → Run anyway`, requirements.
5. **Replace the five stale v1.0 screenshots** with current v1.3.1+ captures (start with `docs/screenshots/fixed/`), and add one screenshot to the hero.
6. **Fix the hero logo:** use a square 128/256 icon instead of the distorted 512×640 PNG; keep the wordmark in HTML.
7. **Add share cards and SEO basics:** canonical, OG/Twitter tags using `brand/flasher/png/flasher-social-1200x630.png`, `robots.txt`, `sitemap.xml`, `favicon.ico`, 180 px apple-touch icon, manifest.
8. **Add the missing trust links:** link "Open an issue" and the device report template; link `getting-started.md`, `troubleshooting.md`, `SECURITY.md`, `THIRD-PARTY-NOTICES.md`.
9. **Correct telemetry wording:** replace "100% local" / "only network call" with accurate "local flashing; optional GitHub check and user-requested downloads".
10. **Add no-JS fallback and ARIA/focus fixes:** `<noscript>` reveal, skip link, `aria-expanded`, real rail buttons/`aria-current`, `:focus-visible`, AA red text, `aria-hidden` emoji, image dimensions.
11. **Publish the working tree changes:** commit/push the 14 fixes, brand/website assets and README 602 count together; do not keep advertising a local-only build on the public site.
12. **Add a small `vercel.json`:** cache headers for `/assets/*` and basic security headers (CSP, nosniff, referrer policy, permissions policy).

## Evidence checked (2026-12-16)

| Check | Result |
|---|---|
| Live page title / description | `SR Flasher — flashing console for A/B Android devices`; meta description present |
| Live version chip | `Latest release: v1.3.1` |
| Live download URL | 302 → `.../releases/download/v1.3/SRFlasher_AllInOne.exe` → **404** |
| Latest GitHub release | `v1.3` (2026-12-06); asset `SRFlasher_v1.3_Portable.zip` only, 7,873,518 bytes; no exe; no SHA256SUMS |
| GitHub tags | `v1.0`, `v1.1`, `v1.2`, `v1.2.1`, `v1.3` — no `v1.3.1` |
| Local build | `SRFlasher/bin/Release/Dist/SRFlasher_AllInOne.exe`, 21,348,864 bytes, SHA-256 `6060e4e19b4890b1798c572141a9c662e391602eff9b79c43508a0caad1dda04`, `NotSigned` |
| Local working tree | `AssemblyInfo` 1.3.1; 14 fix-pass files and website/brand assets modified/uncommitted; local README 602 checks; public README 568 checks |
| Live robots.txt / sitemap.xml / favicon.ico | all **404** |
| Live metadata | no canonical, no OG/Twitter tags, no JSON-LD; only description/theme-color/icon links |
| Live assets | `/assets/rom-tab.png` etc. 200; total page assets ~0.9 MB local (incl. unused assets), no external requests |
| Live HTML | `Content-Encoding: br`, `Cache-Control: public, max-age=0, must-revalidate`; asset cache also `max-age=0, must-revalidate` |
| Site screenshots | 5 PNGs (1938×1038) dated 2025-11-25/26, identical to old `docs/screenshots/*.png`; visible `FLASH CONSOLE · v1.0`; newer v1.3 shots exist in `docs/screenshots/fixed/` |
| Changelog generation | v1.3.1 section has 18 bullets and 33 wrapped lines; generated block drops wrapped lines, shows raw backticks and `Generated from CHANGELOG.md` |
| Fix-pass status | 14/14 fixed in code; 602 tests pass; Release + selftest passed; phone checks pending for R1, R2, R3, R5, I1, I3; visual checks pending for R4, P1–P3 |
| SplitUp / Myusiq | not in this repo; no URLs/sources provided; not reviewed |
