# IndexNode releases

Every IndexNode release (`indexnode-v<version>` plus the moving `indexnode-latest`) is published to two repos:

| repo | by | credential |
|---|---|---|
| `lancec-codebox/appbox` (this one) | `.github/workflows/indexnode.yml`, job `release` | the job's `github.token` |
| `dhindex/releases` (public) | the same job, next step | a one-hour token from the **STS token broker** |

Both use `.github/scripts/indexnode-publish.sh` (versioned release, notes from RELEASE-NOTES.md, sha256 files) and `indexnode-latest.sh` (`latest.json`, uploaded last), so assets and digests are identical. There is no `RELEASES_TOKEN` secret.

## Automatic: through the broker

Broker: `https://sts.ref12cf.workers.dev` (repo `azdevex/sts`, GitHub App "Gh-Auth-Broker-App", id 6315973). The job needs `permissions: id-token: write`. It requests an OIDC token with audience = the broker, POSTs it to `/token` with `{"target":"dhindex/releases","rule":"indexnode-release"}` and gets a token for that one repo (`contents: write`, one hour). If the broker refuses, the job fails and prints the broker's reason; there is no fallback.

The rule is `dhindex/releases:.github/sts/indexnode-release.yaml`: it accepts only `lancec-codebox/appbox` and `dhindex/appbox` on `refs/heads/main`, running `indexnode.yml`.

Why `/token` and not `POST /release` (`releases: publish`): that call takes all assets base64 in one request (60 MB limit) and only creates a new release; IndexNode assets are bigger and `indexnode-latest` is updated in place. The rule also allows `releases: publish` for small releases.

One-time setup (owner): install the App on the `dhindex` org, selected repository `releases` (and `.github` if org-wide rules are ever wanted): https://github.com/apps/gh-auth-broker-app/installations/new/permissions?target_id=360293055

Refusal reasons: "App is not installed on dhindex" means the install is missing; "no rule named indexnode-release" means the rule PR is not merged; "subject does not match" means the run is not on main of an allowed repo.

## Manual fallback

`.github/scripts/indexnode-publish.sh` still works by hand with any gh auth that can write the target repo:

```sh
# from indexnode/, with the built files in dist/
VERSION=1.2.3 TAG=indexnode-v1.2.3 GITHUB_SHA=<sha> GITHUB_REPOSITORY=lancec-codebox/appbox \
  GH_TOKEN=$(gh auth token) bash ../.github/scripts/indexnode-publish.sh dhindex/releases dist
```
