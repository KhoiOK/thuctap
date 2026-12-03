# PHASE 5 — FRONTEND UX/UI & PERFORMANCE

**Phase:** 5 / 10
**Status:** ✅ Complete
**Scope:** the ASP.NET Core MVC front end (`SRC/UserManagement.Web`) — the Razor views,
the client-side scripts and the design system.

---

## 1. The starting point

Phase 0 audited the front end and found that the *visual* layer was already in a good
shape — the previous phases had replaced the prototype with a real design system:

| Check | Result before Phase 5 |
|---|---|
| Design tokens (colour, font, spacing) | ✅ Present — `app.src.css` with a `@layer` structure, a brand ramp, an ink ramp and a surface ramp |
| Typography | ✅ Three families with a clear rule — `Inter` (body), `Plus Jakarta Sans` (display), `JetBrains Mono` (code) |
| Responsive layout | ✅ Sidebar collapses to a drawer under `lg`, the table stacks into cards under `md` |
| Dark mode | ✅ Class-based, applied before the first paint (no flash) |
| Accessibility | ✅ Skip link, `aria-current`, focus traps in the modal, `aria-live` regions |
| Loading state | ✅ Skeleton rows in the list |
| Empty state | ✅ Two distinct variants — "no data yet" and "no result" |
| Duplicate submit prevention | ✅ `FormLock` disabled the submit button |
| Inline validation | ✅ `jquery-validation` + a fallback for the pages without it |
| Toast notifications | ✅ Four variants, safe against HTML injection |
| OCR flow | ✅ Two modes (manual / scan), image preview, confidence badges, manual fallback |

The gaps the audit found were in the **behaviour**, not in the look:

| Gap | Impact |
|---|---|
| **No live search** — the `debounce` helper existed and the search form carried a `data-search-form` hook, but **nothing consumed them** | The user had to press the button for every query |
| **No request cancellation** — there was not a single `AbortController` in the whole front end | An outdated request kept running and could overwrite a newer answer |
| **Duplicate submit** — `FormLock` disabled the buttons but never re-enabled them | A failed submit left the user with a dead button and no way to try again |
| **No duplicate check** — a duplicate was only discovered *after* a full round trip, as a 409 | The user filled the whole form before learning the e-mail was taken |
| **No OCR progress** — the status line changed, but the page looked frozen during the scan | The user did not know whether the scan was running or hung |

---

## 2. What changed

### 2.1 The live search (spec items 13, 14, 9)

**`SRC/UserManagement.Web/Controllers/UsersController.cs` — `GET /Users/Search` (new)**

The JSON twin of the list page. It answers with the rows, the total and the paging
information instead of a whole page:

```csharp
[HttpGet("Search")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public async Task<IActionResult> Search(
    [FromQuery] string? keyword,
    [FromQuery] int page = 1,
    [FromQuery] int pageSize = 10,
    [FromQuery] string sortBy = "createdAt",
    [FromQuery] string sortOrder = "desc",
    CancellationToken cancellationToken = default)
```

Why a separate endpoint instead of a query parameter of `Index`:

* the HTML page is heavy — the layout, the sidebar, the scripts — and re-rendering it
  on every keystroke would waste the bandwidth and the main-thread time of the browser
  for a list of a few rows;
* the answer must be **cacheable in the browser** — the list of users changes rarely,
  so `ETag` / `Last-Modified` on the JSON answer are much more effective than on a
  full page;
* the paging and the sorting of the JSON answer are the ones of the *server*, so the
  pagination of the list stays correct.

**`SRC/UserManagement.Web/wwwroot/js/live-search.js` (new)**

| Behaviour | How |
|---|---|
| **Debounce** | The request goes out only after the operator stopped typing for `DEBOUNCE_MS = 300`. A fast typist produces **one** request, not one per keystroke. |
| **Cancellation** | `AbortController` — a request that is still in flight when a new one starts is **aborted**. The server is never asked to answer a query nobody wants to see any more. |
| **Ordering** | Every request carries a number. An answer whose number is not the newest is **dropped**, so a slow answer of an old query can never overwrite the rows of a newer query. |
| **No duplicates** | The same query is never sent twice (`lastRequested`). |
| **Progressive enhancement** | The form still submits normally. The button and the ENTER key do a **full request**, and the server renders the authoritative result — the server-rendered empty state and the pagination stay reachable. The live search is an enhancement of the *typing*, never a replacement of the form. |
| **Without JavaScript** | The page works exactly as before. |

**The URL follows the query.** When the answer arrives, `history.replaceState` puts the
keyword into the address bar, so the page can be shared, bookmarked or reloaded with the
same result. The back/forward buttons are followed as well.

**`Escape` clears the field** and the list goes back to everything.

**The pager follows the query.** The pager is rendered by the server with the keyword
of the page that was loaded. After a live search the rows on screen belong to a
different query, so the old links would show the page 2 of the *previous* query.
`updatePager()` rewrites the links with the current keyword and updates the
"showing X–Y" summary. When the new result fits on a single page, the pager is hidden
— the page-size selector and the summary stay, they are still useful.

### 2.2 The duplicate submit, done properly (spec item 12)

**`SRC/UserManagement.Web/wwwroot/js/site.js` — `FormLock`**

The old lock disabled the submit buttons and never re-enabled them. If the submit
failed — the browser refused it, or the server answered with an error page the browser
kept — the user was left with a dead button and no way to try once more.

The new lock:

* **ignores a second submit** of the same form (`form.dataset.umSubmitting`) — the
  first one is still running, and sending it twice would create two records;
* **releases the lock** when the page comes back from the back/forward cache
  (`pageshow`) — the browser restores the form, but not our lock;
* **releases the lock** after a safety timeout, so a submit that never navigates can
  never leave the form stuck.

### 2.3 The duplicate check (spec item 9)

**`GET /Users/CheckDuplicate` (new)**

The create and edit forms ask the server whether an e-mail or a phone number is
already taken, so the duplicate is noticed **before** the form is sent:

```csharp
[HttpGet("CheckDuplicate")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public async Task<IActionResult> CheckDuplicate(
    [FromQuery] string? email,
    [FromQuery] string? phoneNumber,
    [FromQuery] Guid? excludeId,
    CancellationToken cancellationToken = default)
```

* `excludeId` — the record that is being **edited** does not conflict with itself.
* The check is a **pre-check, not a guarantee**: the unique index of the database is
  the authority, and the API answers `409` when two operators race each other. The
  check only makes the common case obvious.
* When the server cannot answer (a transport error), the answer is "no duplicate" —
  the form must keep working.

**`SRC/UserManagement.Web/wwwroot/js/duplicate-check.js` (new)** — debounced (400 ms),
cancelled on the next keystroke, and it writes the answer next to the field.

### 2.4 The OCR progress (spec item 4)

**`SRC/UserManagement.Web/wwwroot/js/ocr-progress.js` (new)**

The scan of an identity document takes a few seconds. The user has to know that the
application is working and has not frozen.

The progress is **indeterminate**: the exact duration of a scan is not known in
advance, so a fake percentage would be a lie. What the user gets is honest:

* the steps that are being worked on — *Tải ảnh lên* → *Đọc thông tin* →
  *Đối chiếu kết quả*;
* an animated bar that shows the work is still running;
* an `aria-live` region, so a screen reader follows along.

The animation is switched off under `prefers-reduced-motion: reduce` — the text of the
steps still tells the user what is happening.

The panel is wired into **both** OCR flows:

* the quick create flow (`quick-create-user.js` → `Views/Users/QuickCreate.cshtml`);
* the identity document form (`ocr.js` → `Views/Documents/Form.cshtml`).

### 2.5 The OCR flow, reviewed against the spec

The 11 steps of the spec were checked one by one against the implementation:

| # | Step | Implementation |
|---|---|---|
| 1 | The user picks "add user" | `Thêm User` (top bar) and `Thêm người dùng` (page header) |
| 2 | Manual entry **or** scan | Two mode cards in `QuickCreate.cshtml` (`data-mode-option`) |
| 3 | Upload the front **and** back image | Two file inputs with a live preview; the back is optional for a passport |
| 4 | Show the OCR progress | **New** — `ocr-progress.js` |
| 5 | Show the recognized result | `Views/Documents/_OcrResultPanel.cshtml` — one row per field |
| 6 | Flag the fields with a low confidence | Four badges — *Tin cậy cao* / *Cần kiểm tra* / *Độ tin cậy thấp* / *Không đọc được* |
| 7 | Allow the information to be edited | Every field stays an editable input; the values are pre-filled |
| 8 | The user confirms | The *Tạo User* button — the OCR **never** saves anything by itself |
| 9 | Duplicate check | **New** — `CheckDuplicate` (§2.3) |
| 10 | Save the user and the document | The API creates the user, then the document; the images are uploaded in the same request |
| 11 | Report the result | A toast + the details page of the new user |

**The manual fallback** (the last line of the spec) is present in every failure path:

* a field with a confidence below `MIN_CONFIDENCE = 0.60` is **not** auto-filled, but
  it is still shown in the panel so the operator can check it;
* a value that does not match the format is filled in **with** a warning, so the
  operator sees what the OCR read and corrects it;
* when the OCR service is unavailable, the panel shows the message and the form stays
  fully usable;
* the *Bỏ qua, nhập tay* button clears the scan and leaves the form empty.

The thresholds (`0.60` / `0.85`) must match `Ocr:MinConfidence` / `Ocr:HighConfidence`
on the server — they are written down in a comment in both scripts.

---

### 2.6 The OCR duplication, extracted (audit finding P3-02)

The two OCR flows — `ocr.js` (the identity document form) and `quick-create-user.js`
(the quick create modal) — had been growing apart. They needed the same things:

* the confidence thresholds and the badge that shows them;
* the normalization of a date (`dd/MM/yyyy` → `yyyy-MM-dd`) and of a gender;
* the propagation of a value into an input, so the validation sees it;
* the markup of the result panel — ~25 lines of string concatenation.

Each flow had its **own copy**. A change of the thresholds had to be made twice, and the
two panels had already drifted (the title, the subtitle and the field labels differ).

They now share one module, `wwwroot/js/ocr-shared.js`, which is loaded **before** both
flows (`Views/Documents/Form.cshtml` and `Views/Users/QuickCreate.cshtml`):

```javascript
window.OcrShared = {
    MIN_CONFIDENCE, HIGH_CONFIDENCE,   // the thresholds of the server
    BADGE_ICONS, BADGE_LABELS,
    escapeHtml, kindOf, badgeHtml,
    toIsoDate, toGender,
    hasFile, isPassport,
    applyValue,
    renderFieldItems, renderWarnings, renderPanel, renderEmptyPanel
};
```

The result panel is now a **single** call in each flow, and the two differ only by their
title, their subtitle and their field labels:

```javascript
panelHost.innerHTML = shared.renderPanel({
    title: 'Kết quả quét tự động',
    subtitle: 'Đã đọc được thông tin từ ảnh. Vui lòng kiểm tra lại trước khi lưu.',
    processingTimeMs: data.processingTimeMs,
    fields: fields,
    labels: names,
    warnings: data.warnings
});
```

The `escapeHtml` wrappers that were left over in both files — and that nothing called any
more — were removed.

The **toast** was already shared through `site.js` (`window.Toast`); the OCR flows were
the last screens that still called a local copy, and they now call the shared one.

---

### 2.7 The dead front-end assets, removed (audit finding P3-01)

`wwwroot/lib/` shipped **56 files worth about 9.2 MB** that nothing ever requested: the
unminified `bootstrap.css` / `bootstrap.js` next to their `.min` siblings, the
`bootstrap-grid` / `bootstrap-reboot` / `bootstrap-utilities` variants, the unminified
`jquery.js`, the `.map` source maps and the sources of the vendored libraries.

Only the **four** files that the Razor views actually reference are kept:

```
lib/jquery/dist/jquery.min.js
lib/jquery-validation/dist/jquery.validate.min.js
lib/jquery-validation/dist/additional-methods.min.js
lib/jquery-validation-unobtrusive/dist/jquery.validate.unobtrusive.min.js
```

`app.css` and `app.src.css` are both kept on purpose: the first is the compiled
stylesheet that the layout links, the second is the source of the design-token layer.

The cleanup is locked down by `tests/UserManagement.Web.Tests/AssetHygieneTests.cs`, which
fails if a removed file comes back, if a view links to an asset that does not exist, if a
view links to a non-minified library, or if a token of the source CSS is missing from the
compiled output.

---

## 3. What did NOT change

The audit found no gap in these areas, so they were left alone:

* the **design system** — the tokens, the components and the spacing are already
  consistent;
* the **responsive table** — it stacks into cards under `md` and keeps the gender and
  document columns visible (`.table-responsive tbody td.hidden { display: flex }`);
* the **pagination** — the windowed page numbers, the page-size selector and the
  "showing X–Y of Z" summary are already correct;
* the **OCR confidence badges** and the **inline badges** next to the form fields;
* the **lightbox**, the **confirm modal**, the **toasts** and the **theme toggle**.

---

## 4. The tests

### 4.1 The new suites

| Suite | Tests | What it covers |
|---|---|---|
| `tests/UserManagement.Web.Tests/LiveSearchTests.cs` | 9 | The JSON endpoint: the shape of the answer, the filtering, the empty result, the clamping of the page and the page size, the unknown sort column, the anonymous access, the hooks of the list page |
| `tests/UserManagement.Web.Tests/BrowserLiveSearchTests.cs` | 8 | The **behaviour** of the browser: the rows are replaced without a reload, the debounce collapses the keystrokes, the outdated request is **aborted**, the empty message, `Escape` clears the field, the URL follows the query, the **pager** follows the query, and the fallback **without JavaScript** |
| `tests/UserManagement.Web.Tests/DuplicateCheckTests.cs` | 7 | The duplicate e-mail, the duplicate phone number, the free e-mail, the exclusion of the record being edited, the empty query, the anonymous access, the hooks of the form |
| `tests/UserManagement.Web.Tests/AssetHygieneTests.cs` | 6 | The hygiene of the assets: only the minified libraries are shipped, no view links to a missing file, no view links to a non-minified library, the rendered page requests only the minified variants, the scripts are clean, the tokens survive the CSS compilation |

The browser suite is the interesting one: the debounce and the cancellation are
properties of the **browser**, not of the server, so an HTTP-level test cannot see
them. The abort is observed through the browser's own `RequestFailed` event
(`net::ERR_ABORTED`), which is the only place where it shows up.

### 4.2 The result

```
UserManagement.Api.Tests:  280 tests, 280 passed
UserManagement.Web.Tests:  142 tests, 142 passed
```

**Every test of both suites passes** — including the browser suites of the OCR
(`BrowserQuickCreateTests`, `BrowserDocumentTests`) and the new
`AssetHygieneTests`.

The `BrowserLiveOcrTests` — the suite that needs the **external** PaddleOCR
service — are not part of that number: they are skipped when the service is
not running. They were already in that state before Phase 5.

> The suites need a MongoDB replica set. Point them at a local one with:
>
> ```bash
> # Windows
> set MONGODB_URI=mongodb://127.0.0.1:27017/?replicaSet=rs0
> set MONGODB_TEST_URI=mongodb://127.0.0.1:27017/?replicaSet=rs0
> ```

---

## 5. The files

### New

```
SRC/UserManagement.Web/Controllers/UsersController.cs   GET /Users/Search, GET /Users/CheckDuplicate
SRC/UserManagement.Web/wwwroot/js/live-search.js        the live search of the list
SRC/UserManagement.Web/wwwroot/js/duplicate-check.js    the duplicate check of the form
SRC/UserManagement.Web/wwwroot/js/ocr-progress.js       the progress panel of the OCR scan
SRC/UserManagement.Web/wwwroot/js/ocr-shared.js         the helpers both OCR flows share
tests/UserManagement.Web.Tests/LiveSearchTests.cs
tests/UserManagement.Web.Tests/BrowserLiveSearchTests.cs
tests/UserManagement.Web.Tests/DuplicateCheckTests.cs
tests/UserManagement.Web.Tests/AssetHygieneTests.cs
```

### Changed

```
SRC/UserManagement.Web/wwwroot/js/site.js               the form lock: no more dead buttons
SRC/UserManagement.Web/wwwroot/js/ocr.js                 the progress panel of the document form
SRC/UserManagement.Web/wwwroot/js/quick-create-user.js   the progress panel of the quick create
SRC/UserManagement.Web/wwwroot/css/app.src.css          the styles of the progress panel and of the live search
SRC/UserManagement.Web/wwwroot/css/app.css              the built stylesheet
SRC/UserManagement.Web/Views/Users/Index.cshtml         the hooks of the live search
SRC/UserManagement.Web/Views/Shared/_Pagination.cshtml  the hooks of the pager
SRC/UserManagement.Web/Views/Users/_UserForm.cshtml     the hooks of the duplicate check
SRC/UserManagement.Web/Views/Users/Create.cshtml        loads duplicate-check.js
SRC/UserManagement.Web/Views/Users/Edit.cshtml          loads duplicate-check.js
SRC/UserManagement.Web/Views/Users/QuickCreate.cshtml   the host of the progress panel
SRC/UserManagement.Web/Views/Documents/Form.cshtml      the host of the progress panel
tests/UserManagement.Web.Tests/BrowserNavigationTests.cs  an aborted search is not a failure
```

---

## 6. The findings of the phase

| # | Finding | Resolution |
|---|---|---|
| P5-01 | The `debounce` helper and the `data-search-form` hook existed, but **nothing used them** — the live search was never implemented | Implemented — §2.1 |
| P5-02 | There was not a single `AbortController` in the front end — an outdated request kept running and could overwrite a newer answer | Implemented — §2.1 |
| P5-03 | `FormLock` disabled the submit buttons and never re-enabled them — a failed submit left a dead button | Fixed — §2.2 |
| P5-04 | A duplicate e-mail was only discovered after a full round trip, as a 409 | Fixed — §2.3 |
| P5-05 | The OCR scan had no progress indicator — the page looked frozen | Fixed — §2.4 |
| P5-06 | The `DateOfBirth` field had no `max` attribute — a future date could be entered | The `max` was already rendered by the shared partial (`_UserForm.cshtml`), so the browser rejects a future date on both the create and the edit page. **Verified, no change needed.** |
| P5-07 | The live search replaced the rows of the table, but the **pagination** kept the links of the old result — clicking "page 2" would have shown the page 2 of the *previous* query | Fixed — the live search rewrites the links of the pager with the current keyword |
| P5-08 | The two OCR flows each had their **own copy** of the result panel, of the confidence badge and of the normalization helpers — a change of the thresholds had to be made twice | Fixed — the shared module `wwwroot/js/ocr-shared.js` owns the markup and the helpers, and both flows call it — §2.6 |
| P5-09 | The `wwwroot/lib/` folder shipped 56 unreferenced files (≈ 9.2 MB): the unminified Bootstrap / jQuery, the source maps and the sources of the vendored libraries | Fixed — only the 4 minified files the views reference are kept, and `AssetHygieneTests` locks that down — §2.7 |

---

## 7. How to verify

```bash
# The Web application
cd SRC/UserManagement.Web
dotnet run

# The live search
#   -> /Users, type in the search box
#   -> the rows change without a reload, the URL follows the query
#   -> press Escape: the field is cleared and the list comes back

# The duplicate check
#   -> /Users/Create, type an e-mail that is already taken
#   -> the warning appears under the field

# The OCR progress
#   -> /Users/QuickCreate, pick "Quét CCCD", upload the two images
#   -> the progress panel appears while the scan runs

# The tests
dotnet test tests/UserManagement.Web.Tests/UserManagement.Web.Tests.csproj
```
