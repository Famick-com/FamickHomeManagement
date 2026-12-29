# Changelog

Release notes for the self-hosted Famick Home Management server, published as the Docker image
[`mtherienfamick/homemanagement`](https://hub.docker.com/r/mtherienfamick/homemanagement).

## Unreleased

## 1.1.0 — 2026-12-28

Shared chores and chore due times, the meal planner's week and shopping, calendar editing on the
web, guided work-calendar subscriptions, TV sign-in, and fixes across the app.

### Before you upgrade

Back up your database. The server applies its database migrations automatically on start.

- **Update the server before the Famick app.** Version 1.2.2 of the app saves a chore shared
  between members, which an older server refuses.
- **The daily summary moves to each household's morning.** The `notifications-daily` job now runs
  every hour and sends the expiry, low-stock and task summaries only to households where it is
  8 AM in their own time zone (set by `NotificationSettings:DailyLocalHour`). The crontab baked
  into the image already runs it hourly. If you mount your own crontab, change its
  `notifications-daily` line from `0 7 * * *` to `0 * * * *`; left daily, only households where
  07:00 UTC is 8 AM get a summary.
- **Calendar reminder emails are off by default.** A member who never saved a preference for
  calendar reminders no longer gets them by email; turn it on in their notification settings.
  Saved preferences are kept. With email on, a reminder is sent once: it used to repeat every
  five minutes until the event started when in-app notifications were off.
- **Expect one repeat on the day you upgrade.** The record of what was sent starts empty, so the
  first summary after the upgrade goes out even if nothing changed since the last one, and a
  calendar reminder already sent shortly before the upgrade can be sent once more.
- **Chore due dates follow the household's calendar.** A chore without a due time is due all day
  and becomes overdue only when its day ends, so the morning summary's overdue count no longer
  includes chores due later that day. A chore that has never been done is first due on its start
  date (a weekly or monthly one on its first chosen day after it), or today if it has none.
  Chores gain a due time. The migration fills it in from a start date with a time of day; a
  chore whose start date is at midnight stays due any time that day.
- **Repeating events keep their local time across clock changes.** A series created in summer
  used to show an hour off all winter; it now stays at the time it was created for.
- **Open Food Facts requests carry an email address.** Its API guidelines ask each app to
  identify itself, so requests name the server's first active administrator's email, unless the
  plugin's `contactEmail` setting gives another. When neither is a plain email address, they
  carry the project's URL, as before.
- **Every household keeps an active Admin.** Making the last active Admin an Editor or Viewer,
  deactivating them or removing them is refused. Roles sent to the users API must be defined
  ones, and at least one.
- **"Due soon" defaults to 3 days.** The stock overview and dashboard counted items as due soon 5
  days out, and a stock entry's card 7. Everywhere now uses the product's own expiry warning
  days, or `NotificationSettings:DefaultExpiryWarningDays` (3) when it has none.
- **Stock amounts and prices have a ceiling** of 99,999,999,999,999, what their columns hold. A
  larger value is refused with a validation error rather than failing as it is saved.
- **Storage bin descriptions are limited to 2,056 characters.** A longer description saved before
  the upgrade is kept, and the bin can still be edited as long as that description doesn't change.
- **API clients:** two OpenAPI schema ids are renamed, to `RecipesAddToShoppingListRequest` and
  `ShoppingListsAddToShoppingListRequest`. Regenerate a client built from the document.
- **Home Assistant add-on users:** update the add-on to 0.2.1, which is built on 1.1.0.

### Chores

- **Shared chores.** A chore assigned to two or more members can be shared: all of them are
  reminded, and whoever does it marks it done for everyone. Taking turns becomes an option, with
  a **Take turns** switch beside the web's new **Assigned To** picker. Existing rotations keep
  taking turns.
- **Due times.** A chore can be due at a time of day, or any time that day. The Famick app
  reminds whoever it's for at that time, or in the morning without one, under a new
  **Chores Due** preference.
- **Taking turns follows who did it.** A completion records the signed-in member unless it names
  someone, and the turn passes to whoever comes after them. Undoing the latest completion hands
  the turn back.
- **Skip** moves a chore to its next date and, when members take turns, to the next member.
- A weekly or monthly chore is first due on its chosen day, on or after its start date. A chore
  done late in the evening counts as done that day in the household's time zone.
- A manual chore with a due time is a one-off: due once, at that time on its start date, until it
  is done.
- An equipment maintenance reminder is due on the date picked when the record was added.
- Editing a rotation keeps whoever has the turn. Assigned members, and who did a chore, must
  belong to the household, and an unknown assignment type is refused.
- The web chore history shows local times, and **My Chores** matches the signed-in member.

### Meal planner

- **Shop for the week.** The week's shopping preview no longer needs a list, and **Add to Shopping
  List** adds what stock is short of to the list you choose, topping up items already on it.
- Batch cooking covers a recipe meal's ingredients, not only its products. Quantities are
  counted once, converted to the stock unit where they can be, and rounded up to whole packages.
- After adding a meal, the planner returns to the week being planned. **Select a Meal** opens on
  the web.
- Today and the current week follow the household's time zone.

### Calendar

- **Add a work calendar.** A guided set-up, opened from the Calendar page, subscribes to a
  Google, Microsoft 365 or iCloud calendar, or any other calendar link. It previews the calendar
  before saving, and tidies common wrong links (Outlook's HTML page, `webcal://`). Subscriptions
  are managed under External Calendars on the Profile page, no longer in Settings.
- **Reminders for subscribed calendars**, off by default since those calendars usually remind you
  in their own app; turn it on per calendar on the Profile page. Only the calendar's owner
  is reminded, and all-day events are skipped.
- A subscribed calendar can only be viewed, changed, synced or removed by the member who added
  it. Its repeating events appear on every day they happen, from 90 days back to a year ahead,
  up to `Calendar:MaxEventsPerSubscription` (5,000) per calendar.
- **Editing on the web:** an end date and custom repeats save, **Use This Slot** fills in the
  slot's times, and a change to a repeating event asks whether it applies to that occurrence,
  this and future ones, or the whole series. Deletes ask for confirmation.
- New timed events start with a 15-minute reminder.
- All-day events sit on their own day in the web calendar, upcoming events and the ICS feed,
  including older ones saved with a time.

### TV sign-in

- **Sign in a TV with a code.** A device without a keyboard shows a code, and an Editor or Admin
  approves it at `/link` on the server (built from `BASE_URL`). The device gets a household
  credential, not a member's sign-in, and reaches only the endpoints a household dashboard needs.
- Settings lists the household's devices, up to 20, and removing one signs it out at once.
  Admins are emailed when a device is approved, and a device left unused expires.
- A device is removed when the member who approved it leaves, is deactivated, drops below Editor,
  or has their password reset or changed.

### Contacts

- **Export addresses.** Pick one or more tags on the Contacts page and download a CSV with one
  row per household, ready for a mail merge.
- **Add Contact asks where the contact goes:** this household, as a member; a household or
  business you already have; or a new one.
- Phone number edits are recorded in the contact's history. A new relationship is checked before
  it is saved.

### Products, stock and stores

- **One set of barcode rules for every scan,** including a barcode's UPC-A and EAN-13 forms and
  weighed-item (Type 2) codes. A catalog child barcode finds the household's product, and adding
  a product from a lookup finds one the household already has the way a scan does.
- Products from a lookup or typed in get a predictable location and unit. Name search works for
  names with digits.
- Name search on Open Food Facts uses its search service (a new `searchUrl` setting overrides
  the host), and brands read as names ("General Mills").
- Products added from the catalog show the catalog's picture in product search. A barcode scan
  on the web's Stock Overview shows the scanned product's stock.
- Store integrations answer throttling with 429 and a Retry-After, a timeout with 504, and a store
  that can't be reached with 502. A throttled or failed token renewal no longer stops store links
  or product reads. Store location search needs both latitude and longitude without a ZIP code.
- Adding stock in a batch takes each item's own amount, accepts local dates, and takes at most
  500 items.

### Sign-in and accounts

- Resetting a password or deactivating a member ends the sessions started before it. A role
  change takes effect on the next refresh, and the member stays signed in. A deleted account's
  sessions end at once.
- A client can retry a refresh whose answer it never received, and a temporary refresh failure
  no longer signs the web app out.
- The Famick app's push registration belongs to its sign-in session, and one user at a time.
- The data export's description, and its emails, describe the archive as built. Export and
  deletion dates are written out in full.

### Web app

- File upload areas and buttons work again with MudBlazor 9. A replaced picture shows at once.
- Amounts show without trailing zeros ("1" rather than "1.0000").
- Storage bin previews are plain text, item counts say "1 item", and invitations name the
  household once.
- Tasks has a menu entry, and the SMS column appears only when an SMS service is configured.

### API and under the hood

- The OpenAPI document (`/swagger/v1/swagger.json`, served in Development) is generated again,
  with operation ids and the Bearer requirement.
- `POST chores/{id}/assign` on a shared chore returns 400.
- Microsoft packages 10.0.16.

## 1.0.0 — 2026-11-06

The first stable release. It follows `1.0.0-beta.13` (June 2026), so everything below is new to
anyone running a beta image.

### Before you upgrade

Back up your database. The server applies its database migrations automatically on start, and
this release carries several months of them.

- **Every user needs their own email address.** A sign-in email now names one person, compared
  without regard to case or surrounding spaces. If two users share one (`Pat@Example.com` and
  `pat@example.com` count as the same), the upgrade stops and the server won't start. The log
  names the addresses: *"More than one user has the email address(es): … Give each a distinct
  address, or remove the extra users, then restart."* Change or remove the extra users and
  restart. Nothing has been changed at that point.
- **Set `BASE_URL`.** Links the server emails out — verification, password reset, data export —
  are now built from `BASE_URL` in your `.env` (see `.env.example`). Set it to the address people
  use to reach your server, e.g. `https://famick.example.lan`. Left empty, the server falls back
  to the address of whichever request triggered the email.
- **You may need to sign in to the web app once.** The browser now keeps its session in an
  HttpOnly cookie that has a separate name for HTTP and HTTPS. A browser on HTTPS will ask you to
  sign in again after the upgrade; one on plain HTTP carries on.
- **Vehicles are now equipment.** Existing vehicles move to the Equipment list as a *Vehicle*
  kind, keeping their maintenance records, mileage and drivers. They no longer have a separate
  page.
- **The web app sends a Content-Security-Policy.** If your reverse proxy injects scripts into
  pages (analytics, for example), the browser will block them.
- **Home Assistant add-on users:** update the add-on once a version built on 1.0.0 is published.
  It is rebuilt from this image.

### The Famick app

The iOS and Android app is now **Famick** on the App Store and Google Play, and it connects to a
self-hosted server as well as to the cloud. Its source has moved out of this repository. Run
this release, or a later one, with the 1.0 app: earlier beta images don't have some of the
endpoints it uses.

### Recipes

- **Import a recipe from a web page.** Paste a link on the Recipes page. Famick reads the recipe,
  matches each ingredient to one of your products, and places it on the step that uses it. A line
  it can't match keeps its original text, and you can link it to a product later. If you import a
  page twice, Famick offers to open the existing copy instead.
- **Rate recipes** from one to five stars, in half stars. Each household member rates separately,
  and you can sort and filter by the household's average or by your own rating.
- **I Made This** takes a recipe's ingredients out of stock, and shows any line that falls short
  before you confirm.
- **Cook mode** on the web shows one step per screen in large text.
- Cooking times written in step instructions, such as "simmer for 20 minutes", are recognized,
  and the app can start a timer from them.
- The recipe page has a **consolidated ingredient list** that combines repeated ingredients
  across steps.
- Ingredient search lists generic products before specific brands.
- Step instructions are optional, so a step can be just a title and its ingredients. The step
  editor keeps unsaved edits and adds a new step below the list.
- **Add missing to shopping list** counts what's already on the list, buys whole purchase units,
  and leaves out lines whose unit can't be compared with stock, with a note to check them by hand.

### Units and stock

- **Purchase and stock units** are applied throughout. Moving bought items from the shopping list
  into stock converts purchase units to stock units with the product's factor, and divides the
  price per stock unit. Child products follow their parent's stock unit. Existing stock amounts
  are never reinterpreted.
- **Standard volume and weight conversion.** Tag a unit as a standard measure (cup, tablespoon,
  gram, ounce …) and recipe stock checks convert between them.
- **Dash** and **Pinch** units are added, including to existing households.
- Recipe stock checks count child products' stock, and share a product's stock across the lines
  that use it.
- You can clear a stock entry's best-before date or location, and edit entries from the product
  page.
- A parent product holds its own stock rather than only totalling its children's.

### Products and catalog

- The built-in product catalog has refreshed icons and seed data, and updates itself when a new
  release ships changes to it.
- Product search covers your own products and the store together, with fixes for scanning
  by-weight barcodes.
- Barcode lookups are faster and tell a store that's busy apart from one that failed.
- The grocery setup wizard has been removed.

### Household and accounts

- **Invite people** to your household by email.
- **Download your data.** Settings → Download your data builds an archive of your household and
  emails you a link to it.
- **Delete your account,** or your whole household, from the web app or the Famick app. A member
  who leaves can first be emailed a copy of their own data. Contacts they kept private leave with
  them, and shared ones pass to an admin.
- An admin resetting a member's password now emails that member a reset link.
- Admins can no longer change a member's sign-in email.
- A self-hosted server unlocks every feature. It doesn't use cloud subscription plans.
- A server that holds a single household turns away new sign-ups.
- The setup wizard detects your time zone, stores it on the household, and saves heating, air
  conditioning and water-heater details.
- Deleted accounts are purged on a schedule.

### Contacts and calendar

- Each contact has a visibility: private, shared with chosen members, or shared with the
  household. Its owner manages who can see it.
- Calendar and contact feed links belong to the member who created them, and stop working when
  that member leaves the household. Existing feed links keep working.
- Recurring events are validated, and calendar queries cover bounded date ranges.

### Notifications and email

- Reminders reach the Famick app from a self-hosted server without push notifications. The app
  downloads upcoming reminders (calendar, expiring stock, low stock, tasks, chores, maintenance)
  and shows them on schedule, even offline. Expiring stock arrives as one daily digest.
- Notification emails are easier to read on a phone, and support dark mode.

### Sign-in and security

- Passkeys work in the Famick app, and a new account can be created with a passkey alone.
- Where Sign in with Apple or Google is configured, the server checks each provider token against
  the provider's published keys, and binds it to the sign-in attempt that requested it.
- Repeated wrong passwords lock the account for a short time. Sign-in answers the same way
  whether or not an account exists.
- Every session has its own refresh-token family. Sign-out works even after the access token has
  expired.
- One password rule applies wherever a password is set.
- Linking a sign-in to an existing account by email requires an email the provider has verified.
- The web app sends browser-hardening headers and a Content-Security-Policy.
- URL fields accept only `http` and `https` links. Images fetched from a URL, and calendar
  subscriptions, go through an outbound client that doesn't reach internal network addresses.
- Paging and result-count parameters have upper bounds.

### Under the hood

- .NET 10 with current Microsoft packages, and centrally managed package versions.
- Stored files are cached by the browser, and their downloads share a bounded connection pool.
- The web app persists dark mode and applies it before sign-in.
