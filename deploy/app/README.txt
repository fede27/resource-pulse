TimeSloth application containers
=================================

Two images, one Dockerfile (deploy/app/Dockerfile), built by build-images.ps1:

  timesloth-app     the API and the built SPA on ONE origin, https://app.timesloth.it
                    (SPA at /, API under /api). Scaleway Serverless Container.
  timesloth-worker  the signal sweep (triage detector). Scaleway Serverless
                    Container, PRIVATE.

Order: the database is deployed (deploy/db/first-deploy.ps1) and Zitadel is
provisioned (deploy/zitadel/provision-identity.ps1, which writes spa.env, api.env
and login-client-token.txt) BEFORE these. The containers never migrate: the
schema is TimeSloth.Ops's job, and they do not hold the credentials to do it.


1. Build and push
-----------------

  docker login rg.nl-ams.scw.cloud -u nologin --password-stdin   (API secret key on stdin)
  .\deploy\app\build-images.ps1 -SpaEnvFile <dir>\spa.env -Registry rg.nl-ams.scw.cloud/<namespace> -Push

Commit first: the tag is the commit id, '-dirty' when the tree has changes.


2. Container settings
---------------------

Both containers: environment variables (plain) and secrets (Scaleway "secret
environment variables"). Never on a command line, never in the image.

Database - both containers, application role ONLY:

  Db__Host                 instance endpoint host            plain
  Db__Port                 instance endpoint port            plain
  Db__Database             timesloth                         plain
  Db__SslMode              VerifyFull (or VerifyCA)          plain
  Db__RootCertificatePem   the instance CA certificate, PEM  plain (it is public);
                           real newlines, or \n escapes
  Db__MaxPoolSize          app: 20, worker: 5                plain
  Tenancy__AppDbRole       timesloth_app                     plain
  Tenancy__AppDbPassword   password of timesloth_app         SECRET

  The owner credentials (Db__OwnerUser, Db__OwnerPassword,
  ConnectionStrings__timesloth-db) are REFUSED at startup: only TimeSloth.Ops
  connects as the owner.

  Connection budget: the instance has ~85 free connections. Zitadel takes up to
  15, the app 20, the worker 5, Ops 5 while it runs.

  Network: the containers reach the database the same way the Zitadel container
  does (same instance ACL / private network). Serverless Containers have no fixed
  egress address.

App container only - identity (values from api.env):

  Auth__Provider              Zitadel                        plain
  Zitadel__Issuer             https://auth.timesloth.it      plain
  Zitadel__ProjectId          from api.env                   plain
  Zitadel__ApiClientId        from api.env                   plain
  Zitadel__SpaClientId        from api.env                   plain
  Zitadel__LoginClientToken   login-client-token.txt         SECRET
                              (then delete the file)

App container only - the proxy in front:

  ForwardedHeaders__Enabled            true
  ForwardedHeaders__ForwardLimit       1
  ForwardedHeaders__KnownNetworks__0   0.0.0.0/0
  ForwardedHeaders__KnownNetworks__1   ::/0

  Trusting every peer is right ONLY because a Serverless Container is reachable
  solely through Scaleway's proxy: the peer is always that proxy. ForwardLimit 1
  takes the LAST X-Forwarded-For entry, the one the proxy appended, so a client
  prepending addresses changes nothing. Verify after the first deploy (section 4).

Worker only:

  Signals__SweepIntervalHours   24 (the default)
  PORT                          set by the platform; the worker answers it with
                                an empty 204 (ProbeListener) and serves nothing


3. Container shape
------------------

  timesloth-app     port 8080, HTTP/1 (not h2c), TCP probe on 8080
                    min 1 / MAX 1 instance: Data Protection keys and the login
                    throttle are in memory (one instance, by decision). Min 0 also
                    works; the first request then pays a cold start.
                    Privacy: public. Custom domain app.timesloth.it.
  timesloth-worker  port 8080, TCP probe on 8080
                    min 1 / max 1 instance: exactly one sweep at a time.
                    Privacy: PRIVATE.

  Memory: 512 MB is enough to start; watch the metrics.


4. After the first deploy
-------------------------

  - https://app.timesloth.it/        the login page, then the dashboard
  - https://app.timesloth.it/api/me  401 without a token (not the SPA, not 404)
  - Per-client throttling (the X-Forwarded-For check). From the workstation, 21
    quick POSTs to /api/auth/login with body {} : the 21st answers 429. Then,
    within the same minute, ONE from another network (a phone on mobile data):
    it must answer 400, not 429. A 429 there means the proxy chain is longer than
    one hop and every caller shares one bucket: raise ForwardLimit and test again.
  - The worker's log shows "Swept tenant ..." within a minute of starting, and the
    dashboard stops saying the detector has never run.
