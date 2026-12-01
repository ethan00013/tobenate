# Security policy

## Reporting a problem

Do not open a public issue for security problems. Examples:

- a way for another player to control the bots or gain console rights
- a way for a website or another machine to change the bots or files through the dashboard
- anything that exposes server credentials or files

Report it privately through GitHub's private vulnerability reporting on this repository (Security tab, "Report a
vulnerability"), or contact the maintainer through GitHub. Include the commit, the steps to reproduce and the impact.

You will get an answer as soon as possible. Please give a reasonable amount of time for a fix before discussing the
problem anywhere else.

## Scope

The bot is meant to run on your own machine against your own test servers. The dashboard listens on `localhost`
only and is not designed to be exposed to the internet.
