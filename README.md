# SalesforceSync

Synchronize your Salesforce data to your SQL Server.

A console program that copies the objects of a Salesforce org into SQL Server, one table per object, and then brings only what changed. Useful for reporting, BI tools, plain SQL queries, copies or migrations.

It is a rewrite of [Salesforce-to-SQL-Server](https://github.com/Chaos-Tech-Corp/Salesforce-to-SQL-Server).

## Get it

Download the program from [Releases](https://github.com/jachaos/SalesforceSync/releases): there is one for Windows and one for Linux, and neither needs .NET. Linux needs the ICU library (`libicu`).

Or build it with the .NET 10 SDK:

```bash
dotnet run --project src/SalesforceSync -- --help
```

## Configure it

You need:

- A SQL Server 2016 or later (or Azure SQL) database where the user can create schemas and tables.
- In Salesforce, an external client app with the **client credentials flow** enabled, the `api` scope, and a "run as" user that can read the objects you want to copy.

Everything is read from environment variables:

| Variable | Meaning |
|---|---|
| `SFSYNC_SQL_CONNECTION` | SQL Server connection string. **Required** |
| `SFSYNC_CLIENT_ID`, `SFSYNC_CLIENT_SECRET` | Key and secret of the app. **Required** |
| `SFSYNC_LOGIN_URL` | Your My Domain address, such as `https://example.my.salesforce.com`. **Required** for the client credentials flow |
| `SFSYNC_USERNAME`, `SFSYNC_PASSWORD`, `SFSYNC_SECURITY_TOKEN` | Only for the old user name and password flow |
| `SFSYNC_API_VERSION` | Default `v67.0` |
| `SFSYNC_OBJECTS` | Copy only these objects, separated by commas |
| `SFSYNC_SKIP_NAMESPACES` | Managed packages to leave out. Default `ffirule,ffpd_dm,ffvat,ffbf,fferpcore,ffps,pi,PowerLoader`; an empty value copies them all |
| `SFSYNC_MAX_TEXT_LENGTH` | Text areas longer than this are left out. Default 32768 |
| `SFSYNC_SCHEMA` | Schema of the copied tables. Default `dbo` |
| `SFSYNC_METADATA_SCHEMA` | Schema of the program's own tables. Default `data` |
| `SFSYNC_ADOPT_EXISTING_TABLES` | `true` to take over tables that are already there. See [Coming from the old version](#coming-from-the-old-version) |
| `SFSYNC_DROP_REMOVED_TABLES` | `true` to drop the copied tables whose object is gone or excluded. Default `false` |

The user name and password flow is on its way out: Salesforce no longer lets most orgs create connected apps, and external client apps do not support it. Use client credentials for anything new.

## Run it

```bash
salesforcesync                             # everything
salesforcesync --objects Account,Contact   # only these
salesforcesync --reconcile                 # also remove rows deleted for good
```

Schedule it with Task Scheduler or cron. The first run copies everything; if it is interrupted, the next one goes on from the last page saved. Two runs on the same database never overlap: the second one stops.

The exit code is 0 when all went well, 1 when something was not synchronized and 2 when the configuration is wrong. An object that fails does not stop the others.

## What it copies

Each run asks for the records whose `SystemModstamp` is later than the last one copied, minus ten minutes, because a record only becomes visible when its transaction ends. Objects without `SystemModstamp` use `LastModifiedDate`, `CreatedDate` or `LoginTime`; with the last two, changes to old records are not noticed.

Records in the recycle bin are removed from the table. Once Salesforce empties the bin (after 15 days) they can no longer be asked for, so run with `--reconcile` from time to time if the synchronization may stop for longer than that. It compares the ids of every record.

Archived activities are included.

When a field is added, or changes its type or length, the column is added or changed and the object is read again from the start. The table is not recreated. A column whose field disappears stays as it was.

Not copied:

- Objects that are not queryable, are deprecated, or are custom settings, and those named `…Feed`, `…Share` or `…Tag`.
- Objects that can only be queried with a filter, such as `ContentDocumentLink`, and objects without a date.
- Files (`base64`), and compound addresses and locations, whose parts have their own columns.
- The objects you list in `data.TablesToSkip`, along with their history.

| Salesforce | SQL Server |
|---|---|
| `id`, `reference` | `varchar(18)`; `Id` is the primary key |
| Texts, picklists, email, phone, url | `nvarchar(2n)`, because an emoji takes two places, or `nvarchar(max)` over 2,000 characters. A value that still does not fit is cut |
| `boolean` | `bit` |
| `int`, `long` | `int`, `bigint` |
| `double`, `currency`, `percent` | `decimal(28,s)`, with the decimals of the field and at least 4 |
| `date`, `datetime`, `time` | `date`, `datetime2(3)` in UTC, `time(3)` |

The program's own tables are `data.SyncState` (progress and last error of each object), `data.SyncObject` and `data.SyncField` (what Salesforce says about them).

## Coming from the old version

The program does not touch a table it did not create, so with an existing database every object fails until you set `SFSYNC_ADOPT_EXISTING_TABLES=true` for the first run. That run changes the columns to the types above and copies everything again; until an object finishes, the changed columns of its old rows are empty. If you added indexes or constraints on those columns, the change fails and the table is left as it was; remove them first. An empty database is the simplest option.

`data.EntityDefinition` and `data.ObjectDescription` are no longer used; `SyncObject` and `SyncField` replace them.

## Test it

The tests use a simulated Salesforce and a real SQL Server, where they create and drop their own databases:

```bash
export SFSYNC_TEST_CONNECTION="Server=localhost;User Id=sa;Password=...;TrustServerCertificate=true"
dotnet test
```

Every change that reaches `master` is tested and published as a release.

## Licence

GNU Affero General Public License v3.0. See [LICENSE](LICENSE).
