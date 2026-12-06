# BridgePayAgent

## Payment API credentials

Set these environment variables for the account or service running the worker:

| Variable | Value |
| --- | --- |
| `PaymentApi__BaseUrl` | The HTTPS base URL for the BridgePay API Gateway. |
| `PaymentApi__EcrUsername` | The ID of an enabled ECR provisioned in that API environment. |
| `PaymentApi__EcrPassword` | The password for that ECR. Supply it through the service's secret configuration. |

Restart the worker after configuring the credentials. The worker obtains a token from `POST /auth/token` when it needs to send a payment event. It reuses the token in memory and requests another as its reported expiry approaches. A callback that receives HTTP 401 refreshes the token and retries the HTTP request once. Google Application Default Credentials are separately required for Pub/Sub.

## Nightly terminal reports

At 12:30 a.m. Eastern time, the running service reads batch history, latest
batch totals, and any available settlement failures from each configured
terminal. Eastern daylight saving time is applied automatically. Set terminal
auto-batch to finish before collection. The service reads the reports without
closing a batch. If the worker is offline at collection time, it resumes
collection at the next scheduled run.

Deploy the Payments API report migration and Gateway contract before updating
the worker. The existing PaymentApi credentials also authenticate reports.
Pending uploads are kept in a local outbox. The worker sends reports and
retries pending uploads only from 12:30 a.m. until 5:00 a.m. Eastern. Pending
files carry over to the next upload window. On Windows the default is `%ProgramData%\BridgePay\terminal-reports`. Set
`TerminalReports__OutboxPath` to override it. Make the directory writable by the
worker service account and use persistent storage if the worker is containerized.
Check logs for unavailable terminal reports and unresolved outbox uploads.
