# Scout

This runner benchmarks Scout's byte-oriented regular expression engine through
`Scout.Automata`.

By default, the project expects the Scout repository to be checked out next to
the Rebar repository:

```text
src/
  rebar/
  scout/
```

If Scout lives somewhere else, set the `ScoutRepoRoot` MSBuild property or
environment variable before building:

```sh
ScoutRepoRoot=/path/to/scout rebar build -e 'scout/regex'
```

The runner uses the same process-boundary protocol as Rebar's other engines,
but keeps timing inside the long-lived runner process. It does not shell out to
the `scout` command for each sample.
