# Security

## Report a concern privately

If **Security → Report a vulnerability** is available on this repository, use it to send a private report. If the button is absent, ask the maintainer for a private channel without posting technical details. Keep sensitive details out of public issues, discussions and pull requests.

Include the affected version or commit, relevant Windows settings, a minimal reproduction using synthetic data, the expected permission boundary and the observed effect. Redact personal identifiers, paths and credentials. Please omit live API keys, session tokens, database exports and full logs.

## Use JARVIS safely

- Check the target and action before approving a desktop operation.
- Use disposable files, windows and browser profiles when testing automation.
- Store credentials outside tracked source files. If a credential was exposed, revoke or rotate it at the provider.
- Review [data handling](docs/privacy.md) before enabling speech or external AI services.
