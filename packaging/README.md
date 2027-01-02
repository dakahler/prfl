# Releasing prfl

Run this on a Mac. It needs the .NET 10 SDK, Xcode's command line tools and Python 3.

```sh
packaging/release.py build              # Makes the files in artifacts/ and uploads nothing
packaging/release.py publish            # Runs the tests, builds, and releases on GitHub
packaging/release.py publish --draft    # The same, but only you can see the release until you publish it there
```

To build for only one platform, add `mac` or `windows` after `build`.

A release has a `.dmg` for Macs with Apple silicon, one for Intel Macs, and a `.zip` for Windows. Its notes are the text in `release-notes.md`, followed by GitHub's list of changes.

For each release:

1. Change the number in `VERSION`.
2. In `release-notes.md`, replace what's new with the changes since the last release.
3. Commit and push. Publishing stops if there are changes that aren't on GitHub.
4. Run `packaging/release.py publish`. This adds the tag, such as `v1.0.0`.

## Set up once

**Certificate.** Join the Apple Developer Program, and create a **Developer ID Application** certificate in Xcode under Settings > Accounts > Manage Certificates. If you have several, set `MAC_SIGNING_IDENTITY` to the one to use.

**Notarizing.** Apple checks the Mac app, so that it opens normally on other Macs. Save your login for this in the keychain, for example with an App Store Connect API key:

```sh
xcrun notarytool store-credentials prfl --key AuthKey_XXXXXXXXXX.p8 --key-id XXXXXXXXXX --issuer XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX
```

Keep the `.p8` file outside this repository. To use a login saved under another name, set `NOTARY_PROFILE`.

**GitHub.**

```sh
brew install gh
gh auth login
```

## Signing the Windows app with SignPath

[SignPath Foundation](https://signpath.org) signs open source projects for free. Windows then shows **SignPath Foundation** as the publisher. Its [conditions](https://signpath.org/terms.html) come first if they differ from this list.

Already done:

- `.github/workflows/windows.yml` tests and builds the Windows zip on GitHub, which SignPath requires.
- All of prfl's Windows files have the same product name and version.
- The main README has the download, uninstall, privacy and code signing policy sections.
- `windows/signpath.xml` tells SignPath which files to sign. SignPath hasn't checked it yet.

Before applying:

1. Make the repository public, and check that the **Windows** workflow succeeds.
2. Try the app on a Windows PC, then publish a release. SignPath only signs what has already been released in the same form.
3. Turn on two-factor authentication for GitHub.
4. Collect links to what other people wrote about prfl, such as reviews, articles and forum discussions. SignPath wants to see a reputation. [One project](https://zenn.dev/shm_7ec/articles/signpath-oss-code-signing?locale=en) that met the other conditions was declined after about six weeks because it had too little of this.

Then [apply](https://signpath.org/apply.html). Mention that prfl is a profiler for developers, that it asks for administrator rights to record with Windows' own `wpr`, and that the zip contains the .NET runtime.

After being accepted:

1. Turn on two-factor authentication for SignPath. Create the project there with `windows/signpath.xml`, and connect it to GitHub as [SignPath describes](https://docs.signpath.io/trusted-build-systems/github).
2. Save SignPath's API token as the repository secret `SIGNPATH_API_TOKEN`.
3. Add a signing step after the upload in the workflow. It needs `skip-decompress: true`, because the zip is uploaded as it is, and the `version` parameter. Don't run it for pull requests.
4. Change `release.py publish` to release the signed zip from GitHub instead of building its own.
5. In the main README, replace the **Windows** line of the policy with: "Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)". Don't say this any earlier. Also remove the warning from `release-notes.md`.

## Keeping secrets out of the repository

- Certificates and passwords stay in the keychain, and the script only refers to them by name.
- Git ignores `.p8`, `.p12`, `.pfx` and provisioning files, in case one ends up here.
- The build stops if a program contains the path of your home folder.
- The signature in the Mac app shows the name on your developer account to anyone who downloads it.
