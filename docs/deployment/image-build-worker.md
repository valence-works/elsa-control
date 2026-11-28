# Elsa Control image build worker

The public API owns customer sign-in and workspace authorization. The worker owns
Docker, the read-only package snapshot, and persistent build history. Give the
Linux VM a private address, accept TCP 8443 only from the Control egress subnet,
and keep the Docker socket local to the VM. The worker verifies images in
containers with networking disabled.

1. Mirror a matching Foundation and profile builder into the private pilot
   registry. Use digest references and build them for the host's architecture.
   Assemble an offline NuGet snapshot with the Essentials lock and shell files,
   the approved catalog, and every dependency needed by the selected packages.
2. Publish the Control API with
   `dotnet publish src/Hosting/ElsaControl.Api -c Release -p:SkipAdminConsoleBuild=true -o "$WORKER_CONTEXT/app"`.
   In the same build context put `snapshot/baseline/packages.lock.json`,
   `snapshot/baseline/shells.json`, `snapshot/catalog.json`, and the offline
   `snapshot/feed` directory. Build `infra/image-build-worker/Dockerfile`
   with digest references for `DOCKER_TOOLS_IMAGE` (Docker CLI and Buildx) and
   `DOTNET_IMAGE` (ASP.NET 10). Push the worker image to the private registry.
3. Install Docker Engine and Buildx on the VM. Give its system-assigned identity
   registry push access scoped to the pilot registry and read access to the
   worker access key in Key Vault. The key is a 64-character lowercase hex
   string. Give the Control app's Key Vault reference identity access to the same
   secret. Run `infra/image-build-worker/install-service.sh` on the VM with the
   digest references and pilot workspace ID. Record the printed TLS fingerprint.
4. On the Control API configure `ImageBuildPilot__Workspaces__0`,
   `ImageBuildPilot__WorkerUrl`, `ImageBuildPilot__WorkerCertificateSha256`,
   and `ImageBuildPilot__WorkerKey` as a Key Vault reference. Keep workspace IDs
   aligned on both hosts. Build inputs and queue storage live on the worker.
5. Sign in to Control as an approved workspace owner, review and build Essentials
   and a custom profile, and pull each returned digest with registry authorization.
   Provision registry access to the workspace's output repository. Keep the
   snapshot and worker artifacts private. Enable the Hub handoff after this check.

For rollout or rollback, change the pinned worker or public API image through the
usual release process. Preserve `/var/lib/elsa-image-worker` across worker
restarts. Disable the Hub entry first if the public endpoint must be withdrawn.
