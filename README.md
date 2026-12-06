# BridgePayAgent

## Payment API credentials

Set these environment variables for the account or service running the worker:

| Variable | Value |
| --- | --- |
| `PaymentApi__BaseUrl` | The HTTPS base URL for the BridgePay API Gateway. |
| `PaymentApi__EcrUsername` | The ID of an enabled ECR provisioned in that API environment. |
| `PaymentApi__EcrPassword` | The password for that ECR. Supply it through the service's secret configuration. |

Restart the worker after configuring the credentials. The worker obtains a token from `POST /auth/token` when it needs to send a payment event. It reuses the token in memory and requests another as its reported expiry approaches. A callback that receives HTTP 401 refreshes the token and retries the HTTP request once. Google Application Default Credentials are separately required for Pub/Sub.
