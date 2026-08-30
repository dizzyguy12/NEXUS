# Code signing

NEXUS is a desktop application that people download and run. Windows treats an unsigned
executable from the internet as suspect, and it is right to. This document explains what
the project owner has to buy, how to configure it, and what changes for users afterwards.

**Current state: the published artifacts are not signed.** No Authenticode certificate
exists for this project. The build pipeline is finished and verified, but it has nothing to
sign with. Everything below is what remains for a human to do.

## What a user sees today

Downloading and running an unsigned `NEXUS-2.0.0-Full-Setup.exe`:

1. The browser may warn that the file "isn't commonly downloaded" and require a second
   click to keep it.
2. Windows shows a blue **Microsoft Defender SmartScreen** dialog: *"Windows protected your
   PC"*. The default button is **Don't run**. Running it requires clicking *More info*, then
   *Run anyway*.
3. The publisher on the UAC prompt reads **Unknown Publisher**.

Most people stop at step 2. That is the cost of shipping unsigned, and it is why this is a
release blocker rather than a nice-to-have.

## What to buy

Since June 2023 the CA/Browser Forum requires the private key for a publicly trusted
code-signing certificate to live on certified hardware — a FIPS 140-2 Level 2 (or Common
Criteria EAL4+) token or HSM. **You can no longer download a new code-signing certificate
as a plain `.pfx` file.** Every option below is either a physical USB token or a cloud
signing service.

Prices are approximate and change; confirm with the provider before buying.

| Option | Roughly | Who can buy it | Key lives on | Notes |
|---|---|---|---|---|
| **Azure Trusted Signing** | ~$10/month | Organisations, and individuals on the individual tier | Microsoft-managed HSM | Cheapest realistic route. No hardware to ship or lose. Microsoft verifies your identity; certificates are short-lived and reissued automatically. |
| **OV code signing certificate** | ~$200–600/year | Registered organisations | USB token posted to you | The traditional route. Requires a verifiable business — registration records, a listed phone number. |
| **EV code signing certificate** | ~$300–800/year | Registered organisations | USB token posted to you | Stricter vetting than OV. Historically the fastest route to SmartScreen reputation. |
| **Individual / open-source certificate** | ~$60–250/year | Individuals | USB token posted to you | Certum and a few others issue to individuals. Cheaper, but shipping a token internationally takes weeks. |

Common CAs: DigiCert, Sectigo, GlobalSign, SSL.com, Certum.

**Recommendation for this project: Azure Trusted Signing.** It is an order of magnitude
cheaper, needs no physical token, and works unattended in CI — which matters because the
release pipeline signs six artifacts in one run, and a hardware token will prompt for its
PIN on each one unless you configure single-logon.

### What signing does and does not fix

Signing fixes the **Unknown Publisher** label immediately. Your verified name appears on the
UAC prompt and in the file's Digital Signatures tab, and the installer stops being anonymous.

Signing does **not** switch SmartScreen off on day one. SmartScreen scores reputation per
publisher and per binary, built from how many people download and run your software without
incident. An OV certificate starts with no reputation and accumulates it. An EV certificate
has historically been granted reputation far faster, sometimes immediately — but Microsoft
does not publish the algorithm, does not guarantee it, and has adjusted the behaviour over
time. Expect some SmartScreen friction on a brand-new certificate whichever you buy, and
expect it to fade.

That is not a reason to skip signing. Unsigned means the warning never fades.

## Configuring the build

The pipeline reads its configuration from environment variables, so no certificate detail is
ever committed. Set **one** of the three groups.

### Azure Trusted Signing, or any signtool cloud provider

```powershell
$env:NEXUS_SIGN_DLIB          = 'C:\path\to\Azure.CodeSigning.Dlib.dll'
$env:NEXUS_SIGN_DLIB_METADATA = 'C:\path\to\metadata.json'
```

`metadata.json` is the account and profile descriptor from your Trusted Signing account. The
private key never reaches the build machine; signtool sends it a digest and receives a
signature.

### Hardware token, or any certificate in a Windows certificate store

```powershell
$env:NEXUS_SIGN_CERT_THUMBPRINT = '0123456789ABCDEF0123456789ABCDEF01234567'
```

Add this only if the certificate is in the machine store rather than your user store:

```powershell
$env:NEXUS_SIGN_CERT_STORE_LOCATION = 'LocalMachine'
```

Install the token vendor's driver first; the certificate then appears in
`Cert:\CurrentUser\My` and its thumbprint is what you pass. Find it with:

```powershell
Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Format-List Subject, Thumbprint, NotAfter
```

### Certificate file

```powershell
$env:NEXUS_SIGN_CERT_PATH = 'C:\path\to\certificate.pfx'
```

The password is read from `NEXUS_SIGN_CERT_PASSWORD`. This route only works with a
pre-2023 certificate or an internal CA — new publicly trusted certificates cannot be issued
in this form. The password is redacted from the build log, but prefer one of the routes
above.

### Optional

The timestamp server defaults to `http://timestamp.digicert.com`. To use another:

```powershell
$env:NEXUS_SIGN_TIMESTAMP_URL = 'http://timestamp.sectigo.com'
```

## The release command

Once one of the groups above is set, the entire signed release is one command:

```powershell
.\BUILD-NEXUS.ps1 -All -RequireSigning
```

That produces all three releases, signs every executable and installer, and verifies each
signature. `-RequireSigning` is what makes it a public release build: without a certificate,
without a trusted timestamp, or with even one artifact unsigned, the build stops and
produces nothing. Omit it only for internal builds that will never be published.

Expect the run to take roughly 25 minutes.

Confirm your setup on a single release first, which takes about five minutes:

```powershell
.\BUILD-NEXUS.ps1 -Version 1.0.0 -RequireSigning -SkipTests
```

## What the pipeline guarantees

- Signing happens **after** the build and tests and **before** the artifact is packaged, so
  what ships is what was signed. The application executable is signed before it is staged
  into the installer, so the installed program is signed too, not only the installer.
- `signtool sign /fd SHA256 /td SHA256 /tr <timestamp-url>` — SHA-256 throughout, with an
  RFC3161 timestamp so signatures keep verifying after the certificate expires.
- Every signature is read back with `Get-AuthenticodeSignature` and must report `Valid`.
  Anything else — untrusted root, broken chain, tampered file — stops the release.
- `Assert-EveryArtifactSigned` runs before the checksum manifest is written and fails if any
  artifact in the run went unsigned, catching the partially signed release that the
  individual steps cannot see.
- A signing failure is fatal and unsuppressed. There is no fallback that publishes unsigned
  output.

`build\VERIFY-SIGNING-PIPELINE.ps1` verifies all of this without a production certificate.
It creates a throwaway self-signed certificate, signs a *copy* of a real binary with the
exact production invocation, and confirms both that signtool applied a SHA-256 signature and
a real timestamp, and that verification **rejects** the untrusted certificate. That last
check is the important one: it proves the gate cannot be satisfied by a self-signed
certificate.

> The cloud provider route (`NEXUS_SIGN_DLIB`) is implemented but has not been exercised
> end-to-end, because doing so requires a funded Azure Trusted Signing account. The token
> and file routes share the code path that the verification script exercises. Run the
> single-release command above to confirm your setup before the full release.

## After signing

Verify the shipped files independently of the build log:

```powershell
Get-ChildItem artifacts\*.exe | ForEach-Object { Get-AuthenticodeSignature $_ } | Format-Table Path, Status
```

Every row must read `Valid`. Then confirm on a machine that has never built NEXUS that the
UAC prompt names your organisation instead of Unknown Publisher.

## Rules for handling the certificate

- **Never commit certificate material to Git.** No `.pfx`, no `.p12`, no key files, no
  metadata containing secrets. Keep the certificate out of the repository entirely.
- **Never copy a private certificate into release output.** Nothing under `artifacts\` may
  contain key material.
- **Never print or log passwords, PINs or key values.** The pipeline redacts the certificate
  password from its log; keep it out of shell history and CI logs too.
- In CI, hold these values in the platform's secret store, never in a checked-in workflow
  file.
- A self-signed certificate is not public signing. It will not satisfy `-RequireSigning`,
  and installing one into a trust store to make it appear valid would defeat the check that
  protects users.
