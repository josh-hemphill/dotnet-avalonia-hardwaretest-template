# Windows machine policy

Install policy.json and its release evidence in a dedicated HardwareTest directory under the Windows CommonApplicationData known folder. Protect the directory and file DACLs against inheritance. SYSTEM or Administrators must own them and be the only principals with write, rename, delete or permission-changing access. Give the runtime identity read access. Use separate protected installation and module directories. Keep every component on a fixed local volume. Do not use links, junctions or aliases.

## Standard Windows ancestors

Windows allows ordinary users to create siblings in certain system directories. Both policy readers validate the complete existing path and recognize the same two exceptions only above a dedicated parent.

* At the Windows system volume root, TrustedInstaller may also own the directory. Ordinary accounts may create subdirectories (0x4).
* At the machine CommonApplicationData folder, only when it is ProgramData directly beneath that root, ordinary accounts may have the standard directory Write mask (0x116).

Neither allowance includes deletion, deletion of children, changing permissions or taking ownership. Inherit-only grants on these two containers are checked where they become effective on existing descendants. Every other component remains subject to the full checks. No application setting selects the system paths. A missing known folder identity, unexpected owner or untrusted effective write on a descendant stops the read. The readers hold handles from the volume through the verified file without write or delete sharing.

## Qualification and rollback

Run the WindowsPolicyTests suite and the Windows release workflow before rollout. The hosted fixture uses a unique temporary directory and synthetic data. It leaves system ACLs unchanged. Keep the previous build and its matching policy and release evidence together. Roll back as one unit after stopping station processes. Earlier builds can refuse standard Windows system directories. In that case keep the station out of service until a compatible deployment is qualified. Do not change system directory permissions to make a release pass.
