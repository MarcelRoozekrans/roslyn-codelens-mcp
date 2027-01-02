# Changelog

## [2.30.8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.7...v2.30.8) (2027-01-02)


### Bug Fixes

* **change_signature:** list every rewritten member in cascadedTo ([#923](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/923)) ([a4f4b69](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a4f4b6918cd331c360992b66fc1700db41d99850)), refs [#907](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/907)
* **get_diagnostics:** refuse an unknown severity ([#922](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/922)) ([3c37baf](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3c37baf59f85545a9f2b9b3c2979e913690e3b79)), refs [#908](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/908)

## [2.30.7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.6...v2.30.7) (2027-01-02)


### Bug Fixes

* **find_references:** return a cref as xml_doc, with its tag as the snippet ([#914](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/914)) ([96b3d14](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/96b3d14c5a3d72f83d424133e6a3ba67ad1072ed)), refs [#906](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/906)
* **tools:** name the same project on every load ([#920](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/920)) ([beed8a2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/beed8a2157840764ada143bf01a4d99935a83555)), refs [#893](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/893)

## [2.30.6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.5...v2.30.6) (2026-12-31)


### Bug Fixes

* **analysis:** recognise the self-closing auto-generated header ([#894](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/894)) ([e392688](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e392688a439abc03ff9de2fc56056b421f79dfb2)), refs [#889](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/889)
* **resolver:** tell file-local types of the same name apart ([#897](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/897)) ([8a46e37](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8a46e37360219684a4047ed70a7912639bfa6d58)), refs [#888](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/888)

## [2.30.5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.4...v2.30.5) (2026-12-31)


### Bug Fixes

* **tools:** find attributes in every target framework and list shared reflection once ([#891](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/891)) ([ce7e7f4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ce7e7f4a2c352b4eaeb63c9445594ccde0954090)), refs [#884](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/884)

## [2.30.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.3...v2.30.4) (2026-12-31)


### Bug Fixes

* **tools:** check the code in every target framework's #if branch ([#885](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/885)) ([b33eed4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b33eed479bf65d8003dcbe8b268f772be8ff1948)), refs [#824](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/824)

## [2.30.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.2...v2.30.3) (2026-12-30)


### Bug Fixes

* **rename_symbol:** apply renames in regions only one target framework compiles ([#882](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/882)) ([c576c5e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c576c5eac5fdebc8f885f9c64ce5916504f90015)), refs [#832](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/832) [#809](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/809)

## [2.30.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.1...v2.30.2) (2026-12-30)


### Bug Fixes

* **resolver:** find a nested type and its members without the namespace ([#876](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/876)) ([dd186d7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/dd186d74fd14b1f7f67b5c36143e940f1ee9b528)), refs [#821](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/821)

## [2.30.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.30.0...v2.30.1) (2026-12-29)


### Bug Fixes

* **peek_il:** keep the assembly file that was just read ([#870](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/870)) ([0a270e7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0a270e7e43a1971c24e17f95fdde60b2737fa166)), refs [#864](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/864)
* **peek_il:** list both overloads when a request fits neither exactly ([#873](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/873)) ([520468b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/520468b17e53ede35a0ade5692d216cd514fee17)), refs [#866](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/866)
* warn about a degraded load in the symbol and type lookups ([#874](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/874)) ([e15f35c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e15f35c645d1fa8a4fffdf06a0244c5ff0216f9f)), refs [#834](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/834)

## [2.30.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.29.0...v2.30.0) (2026-12-29)


### Features

* **find_disposable_misuse:** report a value lost through a caught throw ([#867](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/867)) ([5fcf176](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5fcf17639a03be31d6a076c60cfdee588b28fbe0)), refs [#837](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/837)

## [2.29.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.28.1...v2.29.0) (2026-12-28)


### Features

* **peek_il:** choose the assembly and its version ([#863](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/863)) ([8420d09](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8420d0936b63ae94db67201bb1476abd390ab9e2)), refs [#801](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/801) [#802](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/802)

## [2.28.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.28.0...v2.28.1) (2026-12-28)


### Bug Fixes

* **file watcher:** pick up a file saved while its solution loads ([#861](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/861)) ([56ee379](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/56ee37902e6834b4b6df751e1357f567ae7b61a2)), refs [#857](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/857)

## [2.28.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.27.3...v2.28.0) (2026-12-28)


### Features

* **load_solution:** replace a loaded solution only once the new one has loaded ([#856](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/856)) ([4c13919](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4c13919556f3c7f7ce77f6124e55b71d8444b2bf)), refs [#796](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/796)

## [2.27.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.27.2...v2.27.3) (2026-12-27)


### Bug Fixes

* **find_unused_symbols:** follow uses of extension block members ([#854](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/854)) ([ade5c52](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ade5c527bebf99169cd6c413f50d98576d59a146)), refs [#827](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/827)

## [2.27.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.27.1...v2.27.2) (2026-12-27)


### Bug Fixes

* **background tasks:** give every task its own id ([#849](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/849)) ([9eb5f82](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9eb5f8298131ac1483452de27f73f9361f104bed)), refs [#846](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/846)
* **find_implementations:** list the solution's own types before compiled ones ([#853](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/853)) ([3095afe](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3095afed17e7b6686529457fecac9d3af9122bc4)), refs [#820](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/820)

## [2.27.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.27.0...v2.27.1) (2026-12-27)


### Bug Fixes

* **get_code_fixes:** apply the analyzer allowlist to code fix providers ([#848](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/848)) ([3d2c9ce](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3d2c9ce832c7b9b67f69dc7a7105d7c16a39ce65))

## [2.27.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.26.1...v2.27.0) (2026-12-27)


### Features

* **apply_code_action:** refuse to write on a degraded load unless forced ([#844](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/844)) ([5340cb4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5340cb4425054a920b047bb39c5b01e52542d56a)), refs [#816](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/816)
* mark lookup tools read-only so clients can tell them from edits ([#842](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/842)) ([0f1151c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0f1151c69119e92347395710a6f2cc730578b517)), refs [#757](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/757)

## [2.26.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.26.0...v2.26.1) (2026-12-26)


### Bug Fixes

* **find_disposable_misuse:** empty a container only through a local that still refers to it ([#839](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/839)) ([f04d015](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f04d01508ba713ad2165c5e54f9939179cc4fd64)), refs [#743](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/743)

## [2.26.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.14...v2.26.0) (2026-12-26)


### Features

* **find_disposable_misuse:** judge values assigned to an existing local ([#836](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/836)) ([da64e55](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/da64e55f08bc433630f695be7b124426fa29c498)), refs [#740](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/740)

## [2.25.14](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.13...v2.25.14) (2026-12-25)


### Bug Fixes

* **tools:** apply one project filter rule in every tool ([a737246](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a73724690bbb9073064bef83c0ca57c6b7b0dd33)), refs [#748](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/748)

## [2.25.13](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.12...v2.25.13) (2026-12-25)


### Bug Fixes

* **check_architecture:** report rule patterns that match no scope ([e236fd2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e236fd2c00c974dc54d34c430d0a9b851cfa7a72)), refs [#753](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/753)

## [2.25.12](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.11...v2.25.12) (2026-12-25)


### Bug Fixes

* **find_implementations:** return the implementations of a member ([#819](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/819)) ([a616f10](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a616f10d3f346cfa3ed297502546fced484ab25c)), refs [#754](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/754)

## [2.25.11](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.10...v2.25.11) (2026-12-24)


### Bug Fixes

* **load:** report every SDK-style project without restore output ([#817](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/817)) ([82f3bd9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/82f3bd9aef35ee08e1bfebe24a1b53e1b44e68ea)), refs [#774](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/774)
* **performance:** release the superseded solution after a full reload ([#814](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/814)) ([6162ce9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6162ce9a8a83e01b2c48e00316af0d4612b38903)), refs [#790](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/790)

## [2.25.10](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.9...v2.25.10) (2026-12-24)


### Bug Fixes

* **find_references:** search a shared member hierarchy once ([#812](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/812)) ([3f4a3ad](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3f4a3ad3d093c90c78c146ae50a137362c2e6105)), refs [#789](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/789)

## [2.25.9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.8...v2.25.9) (2026-12-24)


### Bug Fixes

* **file watcher:** include a save made right before a query ([#807](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/807)) ([ddc6344](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ddc63441f37f3fe11b53a00d83d8aadb5b9868a3)), refs [#788](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/788)
* **performance:** apply an edit without re-indexing all assemblies ([#811](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/811)) ([887b0a3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/887b0a375455852534127f24586c0962ee570696)), refs [#786](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/786)

## [2.25.8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.7...v2.25.8) (2026-12-23)


### Bug Fixes

* **search_symbols:** return every match and rank by symbol name ([#806](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/806)) ([6a326d5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6a326d58f58b5bc8a064c764c97aeff46a37293f))

## [2.25.7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.6...v2.25.7) (2026-12-23)


### Bug Fixes

* retry a failed reload once per tool call and always name its cause ([#804](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/804)) ([6cba496](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6cba4967067e53760daa118530c454f6c1b69b47)), refs [#798](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/798)

## [2.25.6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.5...v2.25.6) (2026-12-23)


### Bug Fixes

* **peek_il:** read explicit interface implementations and the right overload ([#800](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/800)) ([5e4a7aa](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5e4a7aa57711e168b9d60e1dec2b84b05141cfa9)), refs [#776](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/776)

## [2.25.5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.4...v2.25.5) (2026-12-23)


### Bug Fixes

* **rebuild_solution:** keep the load_solution project filter on every reload ([#795](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/795)) ([436193a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/436193a755219812e12dc5a15c1f47bf7c16c236)), refs [#778](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/778)

## [2.25.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.3...v2.25.4) (2026-12-22)


### Bug Fixes

* **find_unused_symbols:** filter types and members declared only in source-generator output ([#729](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/729)) ([274273a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/274273aa0b233604a129a865dd7fbfe406e298e8)), refs [#725](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/725)

## [2.25.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.2...v2.25.3) (2026-12-21)


### Bug Fixes

* **resolve_stack_trace:** resolve frames of explicit interface implementations ([f4d39fa](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f4d39fa926890756b3651c5bd758c535bebd7bea)), refs [#755](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/755)

## [2.25.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.1...v2.25.2) (2026-12-20)


### Bug Fixes

* skip a snapshot commit when the watcher has refreshed the document since the write ([23991d4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/23991d499c66c252fa1d37df3aeef4636887c1ab)), refs [#764](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/764)

## [2.25.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.25.0...v2.25.1) (2026-12-20)


### Bug Fixes

* report unknown names, arguments and degraded loads, and select overloads by parameter list ([#777](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/777)) ([15d5f12](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/15d5f124fe5d01d224089a22a3ae34c3b478f825))

## [2.25.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.24.0...v2.25.0) (2026-12-18)


### Features

* **find_unused_symbols:** recognise TUnit data-source and hook attributes ([#737](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/737)) ([37cdc34](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/37cdc34af964325083b7e4398d3d73eb7b809a56)), refs [#656](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/656)


### Bug Fixes

* **find_callers:** drop calls through another construction of a generic interface ([32b75d2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/32b75d205c8aa1f9a19379535d46e2714c675419)), refs [#747](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/747)
* **find_callers:** find constructor callers and report an unknown name ([a8b791b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a8b791bcf381b58fc097c82ede60acb710698f72)), refs [#746](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/746)
* **find_disposable_misuse:** clear a container on nested writes and through aliases ([bd4a436](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/bd4a43621d543240ffddd0851f4873e49202271f)), refs [#741](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/741)
* **find_large_classes:** count a property or event once and report only sizes above the thresholds ([#726](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/726)) ([5cffe85](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5cffe856cbc8520f1009cc4a94391dc916ea875a)), refs [#722](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/722)
* **find_unused_symbols:** count a member as used when a call binds to its override ([#727](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/727)) ([2f11c7f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/2f11c7f844ffd3e3f3be0d445e1677909cb09591)), refs [#723](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/723)
* **find_unused_symbols:** judge a declaration in a file compiled by several projects by all of them ([#728](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/728)) ([c3534df](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c3534dfe0ec4ff269038780a860f377af32b3c07)), refs [#724](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/724)
* give find_large_classes and find_god_objects one size per type ([f9d1659](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f9d16594cce15f2bd242554ef059cd54539e0c0e)), refs [#730](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/730) [#731](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/731)
* locate and deduplicate preview edits of unmergeable files and commit by exact path ([0dafa2c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0dafa2ceabb4467f4d6f79e30cdc09bc5f7fc897))
* refuse a file loaded with different text per project as stale ([0dafa2c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0dafa2ceabb4467f4d6f79e30cdc09bc5f7fc897))
* return only the changed spans from rewriting tools and keep every target framework's edits ([0dafa2c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0dafa2ceabb4467f4d6f79e30cdc09bc5f7fc897))
* return only the changed spans from rewriting tools and keep every target framework's edits ([0dafa2c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0dafa2ceabb4467f4d6f79e30cdc09bc5f7fc897)), refs [#751](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/751) [#752](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/752)
* run the compiler-error gate on the text that is written ([0dafa2c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0dafa2ceabb4467f4d6f79e30cdc09bc5f7fc897))
* stop copying assemblies into native memory per call ([5a090c3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5a090c3801d20a245edf2f2b6bb3560838b4ceb9))
* track disposable holders per path in find_disposable_misuse ([#742](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/742)) ([fa59929](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/fa59929e5ab468825109383205b52da3efa738b8))

## [2.24.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.23.0...v2.24.0) (2026-12-11)


### Features

* **find_allocations:** add an allocation audit for a method and its callees ([#673](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/673)) ([bbee9c7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/bbee9c7a38c7f73c31c97ef683f999cc4fac59c9))

## [2.23.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.17...v2.23.0) (2026-12-11)


### Features

* **get_call_graph:** optional dispatch expansion to implementations and overrides ([#681](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/681)) ([d26d184](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d26d1848998729163253801c71e5ee330a933461))

## [2.22.17](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.16...v2.22.17) (2026-12-11)


### Bug Fixes

* **find_unused_symbols:** count members bound by fixed, indexers, interpolated string handlers and collection expressions ([472a127](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/472a1272658592076e473ede80753c3537ec88ae)), closes [#633](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/633)

## [2.22.16](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.15...v2.22.16) (2026-12-09)


### Bug Fixes

* find members that exist only in another target framework ([9abfdf6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9abfdf6a4e87e765f88f2e842ced100fa0eaad8a)), closes [#605](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/605)
* label symbols of linked and generated files with their own project ([218d6e0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/218d6e0e2913d8e6c22fb9721452a57f116c2873)), closes [#605](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/605)
* show both parts of a partial event in get_method_source ([7d08fb2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7d08fb2402eaad5c3dc246c360034c7153c5fafc)), closes [#605](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/605)

## [2.22.15](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.14...v2.22.15) (2026-12-09)


### Bug Fixes

* **get_call_graph:** stop walking a synthesized member as its whole type ([8e0cee3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8e0cee39216253d5f5cf1490ee614bf7a70b8b0b)), closes [#680](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/680)

## [2.22.14](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.13...v2.22.14) (2026-12-08)


### Bug Fixes

* **find_async_violations:** skip an antecedent read through any helper parameter ([f7821f8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f7821f8bfda83b05d1c9e20e88c2f7cffb0db8de)), closes [#674](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/674)
* **symbols:** Keep same-compilation targets apart and name projects ([7e2e461](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7e2e4611437b58e33f58b72f628277df79b74ace))

## [2.22.13](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.12...v2.22.13) (2026-12-08)


### Bug Fixes

* attribute .NET 11 Razor declaration files to their markup; stop pinning the fixture SDK ([93a4d33](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/93a4d330584654cc80c0bd68a4bd706ab66e5cb5)), closes [#560](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/560)
* **find_naming_violations:** apply each project's naming rules to a l… ([e335731](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e335731f7fd872edd9d460139508845c6fe7e75e))
* **find_naming_violations:** honour .editorconfig naming rules; don't flag constants or &lt;Main&gt;$ ([e335731](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e335731f7fd872edd9d460139508845c6fe7e75e))
* **find_naming_violations:** honour .editorconfig naming rules; don't… ([e335731](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e335731f7fd872edd9d460139508845c6fe7e75e)), closes [#612](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/612)
* **find_naming_violations:** name the project that compiled a built-i… ([e335731](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e335731f7fd872edd9d460139508845c6fe7e75e))

## [2.22.12](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.11...v2.22.12) (2026-12-07)


### Bug Fixes

* **analyzers:** pass the project's AdditionalFiles and .editorconfig options to analyzers ([9abdead](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9abdeade30e31cd5a6d8936e1fec338406e94107)), closes [#688](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/688)

## [2.22.11](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.10...v2.22.11) (2026-12-06)


### Bug Fixes

* **get_di_registrations:** report the DbContext pool/factory helpers and AddTypedClient ([b40a88d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b40a88df77f21925c46513db023a0147d5812fbd))

## [2.22.10](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.9...v2.22.10) (2026-12-06)


### Bug Fixes

* **find_disposable_misuse:** count a hand-off only when every path releases the value ([16e0d2e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/16e0d2e4efccef494bbaa3a4b4116063e7ea5367))

## [2.22.9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.8...v2.22.9) (2026-12-05)


### Bug Fixes

* keep a solution loaded when no file watcher can start ([#685](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/685)) ([ed93b7c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ed93b7c029dffe669d39a659c1bb17349ef3c17a))

## [2.22.8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.7...v2.22.8) (2026-12-03)


### Bug Fixes

* **tests:** restore the FilterableSolution fixture before the tests load it ([#678](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/678)) ([710be93](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/710be9343785d435da65ca301de4dc1fa75cf497)), closes [#672](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/672)
* **tests:** stop the fixture restore from inheriting the MSBuildLocator SDK pin ([#670](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/670)) ([aa3dcb2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/aa3dcb2a90152c4b4fbed7ba098ff8226ad264d2)), closes [#571](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/571)

## [2.22.7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.6...v2.22.7) (2026-12-03)


### Bug Fixes

* **find_disposable_misuse:** don't report fluent calls that return their receiver ([9f33e66](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9f33e66b6f4ea8371405c9563728149c89b651eb)), closes [#635](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/635)
* **find_references:** classify a target-typed new as object_creation ([3447d67](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3447d676696d3dddae31b77433ed3060dcadb191)), closes [#644](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/644)
* **find_unused_symbols:** report an unused nested type once ([dce5d0d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/dce5d0d2fd1bab7ca3f8fd4bb419b4697cd64635)), closes [#647](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/647)
* **get_project_health:** report a multi-targeted project as one row ([56c3ae4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/56c3ae46b2b5e877af6b4f6652496bc53db7bb82)), closes [#617](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/617)

## [2.22.6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.5...v2.22.6) (2026-12-03)


### Bug Fixes

* **find_async_violations:** don't report blocking reads of a continuation's antecedent ([4a400c0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4a400c0d903f0c468fc8e03d7047deffc69b5d4c)), closes [#636](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/636)

## [2.22.5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.4...v2.22.5) (2026-12-02)


### Bug Fixes

* **find_disposable_misuse:** report locals of a type parameter constrained to a disposable ([8e931ac](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8e931acc2a8d3f0cb391ae5b168e667eeb1cb9a6)), closes [#642](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/642)

## [2.22.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.3...v2.22.4) (2026-12-02)


### Bug Fixes

* report same-named types of different projects as ambiguous targets ([3e0464a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3e0464a80a548d517b13d1f476b8fcbc05220b50))

## [2.22.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.2...v2.22.3) (2026-12-02)


### Bug Fixes

* **find_disposable_misuse:** report only values the method owns ([804b3cc](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/804b3ccd4254447df325c23d9f9c42e20c865835)), closes [#614](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/614)

## [2.22.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.1...v2.22.2) (2026-12-01)


### Bug Fixes

* match dead-code filter attributes by namespace ([3cd5d52](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3cd5d5282cfe82bf806bd28e5349f43d32d22915)), closes [#649](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/649)

## [2.22.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.22.0...v2.22.1) (2026-12-01)


### Bug Fixes

* report AddHttpClient, AddHostedService and AddDbContext registrations ([af1506e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/af1506e455a13742006b401e6584a708143b80fd)), closes [#646](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/646)

## [2.22.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.21.4...v2.22.0) (2026-12-01)


### Features

* **find_unused_symbols:** treat BenchmarkDotNet members as entry points ([7c6718a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7c6718a9e22407e1c12278950a741687883b5d52)), closes [#611](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/611)

## [2.21.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.21.3...v2.21.4) (2026-11-30)


### Bug Fixes

* **find_async_violations:** skip GetResult after a completion check ([544b3e8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/544b3e88d33b71ccd586c33a161340827939ddef)), closes [#613](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/613)

## [2.21.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.21.2...v2.21.3) (2026-11-30)


### Bug Fixes

* **find_disposable_misuse:** don't report Task locals and discarded tasks ([62ac81d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/62ac81dedc2101d43c46cb52b86b3e883e45949f)), closes [#634](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/634)
* **find_unused_symbols:** count members the compiler binds implicitly ([27d95ec](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/27d95ecad2beecc483b3c8c5efa0a4881d014f2b)), closes [#610](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/610)

## [2.21.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.21.1...v2.21.2) (2026-11-29)


### Bug Fixes

* **find_tests_for_symbol:** follow interface and virtual dispatch ([e832f85](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e832f85db96058da73d4bd749351a04f3aaf3a63)), closes [#615](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/615)
* **find_unused_symbols:** skip implicit interface implementations ([545432f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/545432fce4f6d941f16911ea328cf0cd2badcb70)), closes [#609](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/609)

## [2.21.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.21.0...v2.21.1) (2026-11-29)


### Bug Fixes

* **analyzers:** resolve analyzer dependencies from the analyzer's own directory ([746da61](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/746da61466839030e23f41b45f24981c967494bf)), closes [#630](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/630)
* **find_unused_symbols:** count methods named by nameof as used ([37d6068](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/37d606844d157f0987f8abbfb945afe6286456a0)), closes [#623](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/623)
* **get_project_health:** list errors before warnings in hotspots ([21dcf6e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/21dcf6e901c1976f358178166ecf01f11fe2260c)), closes [#628](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/628)

## [2.21.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.20.4...v2.21.0) (2026-11-28)


### Features

* optional per-call solution argument on solution-bound tools ([b3dc240](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b3dc240c3b7416f4d931b1d2c361e40ba3179078)), closes [#606](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/606)

## [2.20.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.20.3...v2.20.4) (2026-11-27)


### Bug Fixes

* report legacy and SDK-style projects MSBuild could not resolve ([72ae60e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/72ae60e21edbbd5709730c36fc39322fabd2eb91)), closes [#599](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/599)

## [2.20.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.20.2...v2.20.3) (2026-11-27)


### Bug Fixes

* return memory to the OS after unload_solution ([c9fe93b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c9fe93b675993944d7e7bb902e35a82240027dd7)), closes [#595](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/595)

## [2.20.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.20.1...v2.20.2) (2026-11-27)


### Bug Fixes

* load legacy .NET Framework projects on Windows ([c6146f7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c6146f7b0d56120b12a1b12c0a23195e1225e658))

## [2.20.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.20.0...v2.20.1) (2026-11-27)


### Bug Fixes

* unify type identity across target frameworks and keep same-named types ([0a8a5dc](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0a8a5dcfe4b7e23f4d53f40b57f2c5a671c46c82)), closes [#589](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/589) [#590](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/590)

## [2.20.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.19.2...v2.20.0) (2026-11-25)


### Features

* add --tools option to register only selected tools ([#592](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/592)) ([6f9cab9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6f9cab9fa10fc8fdd8a5a92a04369af8df795b21))

## [2.19.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.19.1...v2.19.2) (2026-11-24)


### Bug Fixes

* match symbols across compilations in five tools ([#587](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/587)) ([dc45178](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/dc45178f1cf56885f1f675a0cff19b8f977da1b6))

## [2.19.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.19.0...v2.19.1) (2026-11-17)


### Bug Fixes

* embed PDBs so Go to Definition shows the package source ([69a4f11](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/69a4f11582d25544fe26c739d62053ba9de170e5))

## [2.19.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.18.2...v2.19.0) (2026-11-13)


### Features

* **get_task_status:** wait on the server for a running task (waitSeconds) ([1b5147a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/1b5147a335cc5d7fd6f1371a040ec109fdbdbbe4)), closes [#550](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/550)
* support net11.0 ([#558](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/558)) ([2ef948f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/2ef948fb569ab25c2989ebc56f4d77bed639b991))


### Bug Fixes

* **get_generated_code:** name the generator from its identity, shared with get_source_generators ([19ca8c6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/19ca8c69e9897cbe85943dfb2af49b7f38ad0f24)), closes [#549](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/549)

## [2.18.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.18.1...v2.18.2) (2026-10-13)


### Bug Fixes

* **plugin:** launch the MCP server through dnx instead of a global tool ([#498](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/498)) ([9f75ce2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9f75ce236cfb05be6cb63fcf0973cf7529154b9f))

## [2.18.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.18.0...v2.18.1) (2026-09-17)


### Bug Fixes

* detect test projects from MSBuild-evaluated metadata references ([#407](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/407)) ([091e63d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/091e63de7375cf4d775a1d6145557678e86c3d0e))

## [2.18.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.17.0...v2.18.0) (2026-08-21)


### Features

* attribute generated-code results to their authored markup ([#404](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/404)) ([e4199f3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e4199f3da830f2a6ee293044560ce87ca69499e0))


### Bug Fixes

* resolve generated-code blind spots surfaced by [#399](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/399) ([#402](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/402)) ([054fe93](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/054fe9377b7980eeec69399b5cfdb36c7c92619b))
* run the SDK's source generators by matching its Roslyn version ([#399](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/399)) ([#400](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/400)) ([a0eaee9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a0eaee975ad249b9f6dea3a573ede92886a8817c))

## [2.17.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.16.2...v2.17.0) (2026-08-14)


### Features

* add streamable HTTP transport behind --http flag ([#381](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/381)) ([0e9fa50](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0e9fa50de596b465b6695a1152a02269df72578f))

## [2.16.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.16.1...v2.16.2) (2026-08-12)


### Bug Fixes

* **build:** let contributors opt out of ZeroAlloc.Analyzers ([#376](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/376)) ([77502c2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/77502c24ee014b74e933207ab2de3d334da6c80c)), closes [#369](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/369)

## [2.16.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.16.0...v2.16.1) (2026-07-28)


### Bug Fixes

* **ci:** re-authenticate on every MCP Registry publish attempt ([#352](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/352)) ([831db6e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/831db6e6c19dbe81fcbed45274475d9f11b707ad))

## [2.16.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.15.0...v2.16.0) (2026-07-28)


### Features

* Docker support and glama.json for Glama indexing ([#348](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/348)) ([ece420e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ece420e2f8e430724389808e1a37a44275977c3f))


### Bug Fixes

* **docs:** document the solution arguments the server actually accepts ([#350](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/350)) ([dd695d8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/dd695d8db7f274d8fddef1467a0e1c62cf4dd04c))

## [2.15.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.14.0...v2.15.0) (2026-07-28)


### Features

* publish an npm launcher package for npx installs ([#345](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/345)) ([57d1012](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/57d10124475190009cc8dd8ab35bff17582f7d09))

## [2.14.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.13.0...v2.14.0) (2026-07-22)


### Features

* cognitive complexity and nesting depth, and correct three cyclomatic defects ([#338](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/338)) ([8f1712a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8f1712a42dc6de2bb129b88101cea183fe250040))


### Bug Fixes

* **deps:** keep brace-expansion on 1.x — v5 breaks minimatch at runtime ([#334](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/334)) ([0176e8d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0176e8d00dae3eba97b28e0f203f5af7482758f7))
* **trust:** survive transient file locks when persisting trust ([#337](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/337)) ([3c19b49](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3c19b49b3ddeef82844afac0242ffa25f6e69713))

## [2.13.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.12.0...v2.13.0) (2026-07-22)


### Features

* get_instantiation_options — how do I construct this type ([#327](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/327)) ([d17352c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d17352c33ca043118fb29f68eb9a06655999ff3b))


### Bug Fixes

* **deps:** pin brace-expansion to 1.1.16 to clear the DoS alert ([#329](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/329)) ([7f4201b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7f4201b43c0fe93fb468d9ee524b8e1c1ec03b0e))

## [2.12.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.11.1...v2.12.0) (2026-07-21)


### Features

* get_extension_methods — which extension members apply to a type ([#319](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/319)) ([d1b7709](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d1b7709194142f98ff1316d2ef269927d2d3f340))

## [2.11.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.11.0...v2.11.1) (2026-07-21)


### Bug Fixes

* stop find_async_violations and find_disposable_misuse double-counting ([#317](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/317)) ([69b27b4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/69b27b47c5705443c0d4d7a974b5e263d3822c86))

## [2.11.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.10.0...v2.11.0) (2026-07-20)


### Features

* check_architecture — enforce layering rules over the semantic type graph ([#314](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/314)) ([147d87e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/147d87e6bf1175c7b145f90e9ece52339a10f3e1))

## [2.10.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.9.0...v2.10.0) (2026-07-20)


### Features

* change_signature — add, remove, and reorder parameters across the solution ([#313](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/313)) ([7c03252](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7c032521a55283518a2096b38cec79265450ae6c))


### Bug Fixes

* commit apply_code_action writes to the in-memory snapshot ([#311](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/311)) ([c04de74](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c04de749e8c9878a9321c8b86e1d331355fd8aa2))

## [2.9.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.8.0...v2.9.0) (2026-07-20)


### Features

* exception-flow trio — escape analysis, throw sites, catch blocks ([#309](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/309)) ([8ebaefe](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8ebaefe5b2632ebfc0404e75bf98f52a9ca96f38))

## [2.8.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.7.0...v2.8.0) (2026-07-20)


### Features

* classify find_references results by reference kind ([#307](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/307)) ([07600dd](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/07600dd2316de081aae6bc6e830836680121cd8b))

## [2.7.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.6.0...v2.7.0) (2026-07-19)


### Features

* get_method_source — member source bodies by name, batch-friendly ([#305](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/305)) ([03cdbd8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/03cdbd8ec16554c4a6c698b09498687884e351f9))

## [2.6.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.5.0...v2.6.0) (2026-07-19)


### Features

* resolve_stack_trace — map pasted stack traces to source, demangling compiler names ([#301](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/301)) ([016ccc3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/016ccc3bf340dbbd2a5739fb1103e55e22a74b78))


### Bug Fixes

* harden resolve_stack_trace for real-world trace shapes ([#304](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/304)) ([ee027fe](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ee027feb9bfcd488aa085c6cd09856750a2ac956))

## [2.5.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.6...v2.5.0) (2026-07-19)


### Features

* rename_symbol — solution-wide safe rename via Roslyn Renamer ([#298](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/298)) ([74b8024](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/74b80248bd2e9791220cc379e591f52ec301f432))


### Bug Fixes

* harden rename_symbol — conflict gate, write safety, snapshot commit, generic lookup ([#300](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/300)) ([3bc2bcf](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3bc2bcf7565e33a1c9bc5a30506a9b67c27d407e))

## [2.4.6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.5...v2.4.6) (2026-07-15)


### Bug Fixes

* **rebuild:** serialize rebuild_solution with the watcher auto-rebuild ([#292](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/292)) ([b8860a1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b8860a1357fc3f8680940051034bfbf1a03ac8ad))

## [2.4.5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.4...v2.4.5) (2026-07-15)


### Bug Fixes

* **rebuild:** don't drop edits made during a rebuild; harden edge-case tests ([#288](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/288)) ([4897d1e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4897d1e9062a83a054e68404a516a11eca4581e6))

## [2.4.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.3...v2.4.4) (2026-07-15)


### Bug Fixes

* incremental rebuild returns consistent symbols after watcher edits ([#282](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/282)) ([#283](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/283)) ([78cab92](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/78cab92f138a5f5d01fe08997c6d3b8e15cd3340))

## [2.4.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.2...v2.4.3) (2026-07-11)


### Bug Fixes

* **deps:** update docusaurus monorepo to v3.10.2 ([#272](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/272)) ([79be3d2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/79be3d24403f53f030887a3b79cdd516814a1196))

## [2.4.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.1...v2.4.2) (2026-07-09)


### Bug Fixes

* **loader:** harden concurrent MSBuildWorkspace loads against dropped references ([#263](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/263)) ([#265](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/265)) ([e347311](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e3473115d47f6ca5998b78777c05b5aa446a3afc))

## [2.4.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.4.0...v2.4.1) (2026-07-06)


### Bug Fixes

* **analyzers:** shadow-copy analyzer/generator assemblies so bin\Debug stays unlocked ([#254](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/254)) ([#258](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/258)) ([af54626](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/af546267ddf6e87486edc43efde93997f3fa589d))
* **find_uncovered_symbols:** exclude indexers from coverage candidates ([#252](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/252)) ([d52267b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d52267b7e0b77a0225522577a7f7e56df2c026f5))

## [2.4.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.3.0...v2.4.0) (2026-06-18)


### Features

* **load:** async load_solution via background task handle ([#232](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/232)) ([#240](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/240)) ([7bee805](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7bee8050abdd13f2f51a67ed7a85fc3a5ee77b50))


### Performance Improvements

* **loader:** parallelise per-project loading with re-stitch ([#232](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/232)) ([#238](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/238)) ([bc000bb](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/bc000bb2ca17babf78863541654feca305de1fbc))

## [2.3.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.2.3...v2.3.0) (2026-06-18)


### Features

* **loader:** project-filter for load_solution ([#232](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/232)) ([#235](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/235)) ([06b8239](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/06b823925a8ca71efe0b7426120d2ab64a4d9a06))

## [2.2.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.2.2...v2.2.3) (2026-06-16)


### Bug Fixes

* **ci:** retry MCP Registry publish to absorb NuGet indexing lag ([#230](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/230)) ([2eb6b9f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/2eb6b9f12954766d700840e472306d52fef39132))

## [2.2.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.2.1...v2.2.2) (2026-06-16)


### Bug Fixes

* **ci:** suffix CI NuGet pushes with -ci.{run} to prevent version collisions ([#225](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/225)) ([#226](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/226)) ([ad12de5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ad12de52f161cc0ffa04ee36f1b28b8f6540e4f2))

## [2.2.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.2.0...v2.2.1) (2026-06-16)


### Bug Fixes

* **symbols:** tolerate ErrorTypeSymbol in inheritance index ([#222](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/222)) ([#223](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/223)) ([d3b61d8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d3b61d81c614a7495687f236b48acefd309aa2cd))

## [2.2.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.1.0...v2.2.0) (2026-06-10)


### Features

* **symbols:** SymbolSignatureComparer for cross-compilation identity in enumeration paths ([#214](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/214)) ([b34f8c6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b34f8c658d1ee7122c30a2706dacb5fb987e3c3b))


### Bug Fixes

* **bg-tasks:** set Result/ErrorCode/ErrorMessage before flipping Status to terminal ([#212](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/212)) ([272f8ad](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/272f8adb54026dc40c99771adcc78519afd2bc9f))
* **find_references,find_callers:** use SymbolFinder for cross-compilation symbol identity ([#211](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/211)) ([7283122](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7283122abd4c457354814a18eea43c8b33cf1dde))

## [2.1.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v2.0.0...v2.1.0) (2026-05-28)


### Features

* MSBuild timeout + background task store ([#206](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/206)) ([5403cf8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5403cf8358eb50afb969b018f63c3ebb58ba4e61))

## [2.0.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.19.0...v2.0.0) (2026-05-26)


### ⚠ BREAKING CHANGES

* **errors:** structured tool errors + cancellation pass-through ([#200](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/200))

### Features

* **errors:** structured tool errors + cancellation pass-through ([#200](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/200)) ([6cad043](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6cad043f163f6c2a3a0e6dceab84eae618f69a67))

## [1.19.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.18.0...v1.19.0) (2026-05-22)


### Features

* filter false positives from find_unused_symbols (test/MCP/generated/MEF/interop) ([#191](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/191)) ([c6d204f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c6d204fd1417a6e3e1d4bba0ea22a1e6888fbe69))

## [1.18.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.17.1...v1.18.0) (2026-05-22)


### Features

* uniform ToolListResult&lt;T&gt; envelope for all list-returning tools ([#189](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/189)) ([7539ffd](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7539ffd6391efa7badf1bc67c7c4e7c2fffc044a))

## [1.17.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.17.0...v1.17.1) (2026-05-17)


### Bug Fixes

* gracefully handle legacy non-SDK csproj projects ([#175](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/175)) ([#178](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/178)) ([8963e78](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8963e78b8ef7987356558e1a3c8ef20adb23a840))

## [1.17.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.16.0...v1.17.0) (2026-05-11)


### Features

* **security:** trust gate + analyzer allowlist for GHSA-552p-8f74-6x7q ([#168](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/168)) ([eab0164](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/eab01643e3c7ee874804b6a9752ae1811008764a))

## [1.16.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.15.0...v1.16.0) (2026-05-04)


### Features

* add get_operators MCP tool ([fe03ed3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/fe03ed32d6cd27960020a2e16634107362bd5988))
* add models for get_operators ([ef384b6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ef384b6459658657711dcb7102f0afa0124421ba))
* implement GetOperatorsLogic with operator-kind mapping ([e44bfbe](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e44bfbea8b8fbd8b8c2446c8839f7512d4c7c428))
* register get_operators MCP tool ([3294ed0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3294ed03a8e0ac33e16ce97100c1d0130043620b))


### Bug Fixes

* avoid angle brackets in get_operators description so MDX docs build succeeds ([d43597f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d43597f2b5d154520fcc0802abced3e7aee0da64))
* rename CallGraphSamples Money to CallGraphMoney to disambiguate from OperatorSamples Money ([f3da09c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f3da09c812016edf4a33bfc1630fca13448dbc93))

## [1.15.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.14.0...v1.15.0) (2026-05-02)


### Features

* add GenerateTestSkeletonLogic single-method case ([e2905be](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e2905be99fe39371d9710090002a1f1af3339ee4))
* add model for generate_test_skeleton ([e5aece4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e5aece4888e13bfda0e899a254859a1c0a61fc6b))
* add TestFrameworkDetector to identify per-project framework ([71742c7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/71742c74697e5b255a012636c2e0e94b0af613d9))
* cover static-method skeleton generation ([f5042bd](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f5042bd6f2edefb91831880830b449d0b8fec175))
* emit Assert.Throws stub per distinct exception type ([e942ef3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e942ef35c177bb584c65cb415f5953dfec650ffc))
* emit async stub for Task-returning methods ([4a7c318](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4a7c3183eae5d2e78cd1c4d0825a9470bd953876))
* emit Theory + InlineData for primitive-param methods ([431fdb0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/431fdb02b0840d30a32f5b212af0fcd631c94618))
* generate_test_skeleton ([fe08c01](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/fe08c01d629e3c6fb416e6633aa9bdf8419a9bc3))
* register generate_test_skeleton MCP tool ([d8a40c1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d8a40c1ff5e9d72443bb385565e54d93e6da271d))
* surface constructor dependencies as TodoNotes ([9875a04](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9875a04836253980031f1e4ae240d6e08be54dae))


### Bug Fixes

* enforce generated-code skip + parametric throw-stub args ([2527144](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/25271447bdb622a147a2b733406826450d81c478))
* escape generic angle brackets in tool description for MDX ([a3df3a7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a3df3a7098edc55a31e162cf654836ea80b0d959))

## [1.14.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.13.0...v1.14.0) (2026-05-01)


### Features

* add get_test_summary MCP tool ([64a79e7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/64a79e7372a311c76f8d3b6faef9cba93a69a496))
* add GetTestSummaryLogic with tests ([a6eec21](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a6eec2191c3df3d0a1cff9f1990e389a93afb81e))
* add models for get_test_summary ([0f7c664](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0f7c664eb7e375fed1ce8ac8564ca3dac566e1ba))
* register get_test_summary MCP tool ([a4ae431](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a4ae4316e38e029071207731c7d88dccd96e2e09))


### Bug Fixes

* enforce generated-code skip + narrow Microsoft.* exclusion ([345f489](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/345f4899c605961ebdfa2407eb84cf03103938ab))

## [1.13.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.12.0...v1.13.0) (2026-05-01)


### Features

* add find_obsolete_usage MCP tool ([e27e370](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e27e370a69109c64641ab590d83bfd501de872cb))
* add FindObsoleteUsageLogic grouped by deprecation message ([5d253ae](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5d253aece34951636c0f61a1312443a425ae5e7f))
* add get_overloads MCP tool ([6c332c1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6c332c175d4b2625cb7138d5c99e820a62ac16d0))
* add GetOverloadsLogic with tests ([0e5a89c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0e5a89c563cccc8c6310376916f00cc102f94bd0))
* add models for find_obsolete_usage ([91f4799](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/91f47999e16fa92032b32538123462b08992451c))
* add models for get_overloads ([6cc229b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6cc229b0221166829a1bf7d5efa4e9704ce96f32))
* register find_obsolete_usage MCP tool ([3f19180](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3f1918099401be8413f0df6838cef0cdf7bb3a66))
* register get_overloads MCP tool ([b5abd71](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b5abd714eb045348ee47d8aea0f8f744323fcc1b))


### Bug Fixes

* bypass CS0619 in fixture by using nameof() for IsError obsolete ([b555c79](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b555c7943cfc6bb87e76d3a89f5feebc491983e0))
* drop [Obsolete(..., true)] fixture, can't suppress CS0619 in MSBuildWorkspace ([38b4e16](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/38b4e16e24bccf4f4666698ef7af059efcac5972))
* handle conditional-access + qualified-name patterns in nested-skip filter ([6bc0c9b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6bc0c9b3b8b4b8d4d95b201a0400d9050ed69020))
* handle RefKind.RefReadOnlyParameter, cover all ref kinds in tests ([4fd8ecc](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4fd8ecc9fb762a0f1e49a9ca258f653cd673bdbf))
* project-level NoWarn for obsolete diagnostics in TestLib fixture ([f0923d7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f0923d7fa6253240c30beb35b278a26253dcbb90))
* skip pragma-suppressed diagnostics in get_diagnostics ([c5a1791](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c5a1791b57f86a38906040f9b7bc025468a81f7b))
* suppress CS0619 in fixture, document test-project filter, add IsGenerated test ([33c3f6b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/33c3f6b0aa7a3aca387079c0264c709333037d2d))
* trim AdapterProjects to the 3 with PackageReferences ([ace48a2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ace48a2c961d1046594c6962fc3be3be5cd89413))

## [1.12.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.11.0...v1.12.0) (2026-04-30)


### Features

* add find_god_objects MCP tool ([9e19921](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9e19921e0650cd268d37765de010bef5a144297a))


### Bug Fixes

* braced namespaces in fixture, address remaining review issues ([45405af](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/45405af56ecc80e3a32e8922ce344ba58867fe5e))

## [1.11.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.10.0...v1.11.0) (2026-04-30)


### Features

* add get_project_health composite tool ([ea4f001](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ea4f001f7620f7087a37c02c325c5c87f1c2fc30))
* add GetProjectHealthLogic compositing 7 health dimensions ([e85268c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e85268ca4b582fa1e83b58bebd54a4012d53bce1))
* add models for get_project_health ([1d17c7a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/1d17c7a3e854cced756510edd1068fbd908ed3af))
* register get_project_health MCP tool ([f967c7f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f967c7f7495f024cba44cd180b5b641626fff690))


### Bug Fixes

* **deps:** update docusaurus monorepo to v3.10.1 ([1f7d6ae](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/1f7d6ae3c328a5b8839a7619fd88f1bb05421129))
* **deps:** update docusaurus monorepo to v3.10.1 ([dbcb643](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/dbcb643265101322766eb02c2939841c1e2a999b))
* project filter case-insensitive + load-bearing comment ([c51eecb](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c51eecbf636b8937b6ecb4d7d9e5c09c755864d1))

## [1.10.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.9.0...v1.10.0) (2026-04-30)


### Features

* add find_event_subscribers MCP tool ([976b2e6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/976b2e618ea937f5df33b704f65e6063e689d81b))
* add FindEventSubscribersLogic with += / -= site detection ([2d8bb26](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/2d8bb265156ffab3bb9f72a36b52ece781815504))
* add models for find_event_subscribers ([b43fbb4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b43fbb4a5bac13e2ffd470ebfc826d4f8ae2d73d))
* add SymbolResolver.FindEvents helper ([5e7d23d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5e7d23d8a7a7e6c5bd25f5fae976c9b9d534bd24))
* register find_event_subscribers MCP tool ([cec3372](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/cec337247e8e884070adc7d104f66090cab6b329))


### Bug Fixes

* avoid angle brackets in tool description so MDX docs build succeeds ([54c1436](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/54c1436f8a68b50b0740f64c9bf36d0e9cfa5530))

## [1.9.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.8.0...v1.9.0) (2026-04-29)


### Features

* add get_call_graph MCP tool ([c5ead9a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c5ead9ac92933d2a3c26c1482c58edc4ad3cb79c))
* add GetCallGraphLogic with transitive caller/callee BFS ([a801188](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a801188037c18e80ff51ffc6232b24668c4c2c66))
* add models for get_call_graph ([ae3e295](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ae3e29555fccf87a14e8390c2e11900b1eec1a96))
* register get_call_graph MCP tool ([7dc3102](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7dc3102f9f19a5d4dc190136b33ed3f6473c5baa))


### Bug Fixes

* make WalkCallers async and preserve edges to truncated targets ([3797346](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3797346f5604fd5a85c01b92c2f1ecc60bc65551))
* only suppress property-get edge for simple assignment, not compound ([34181df](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/34181df7b15c00d43d89b8049eb716985a3b0cac))
* share maxNodes budget and follow implicit-new/ctor-initializer calls ([8826ee8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8826ee8e73945817abdd9cd97e023e641b5d8746))


### Performance Improvements

* cache SyntaxTree→Compilation map and thread cancellation through callees walk ([7bcc0a4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7bcc0a4e1b0547864f0962b68b28ed2cae7805eb))

## [1.8.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.7.0...v1.8.0) (2026-04-29)


### Features

* add find_breaking_changes MCP tool ([63e6854](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/63e685469a1abc96ff0aa8b5ea2ebb3fa13874cc))
* add FindBreakingChangesLogic with five change-kind diff ([e21059e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e21059e64c5c26f6296515828670301eec4bceb9))
* add models for find_breaking_changes output ([0106c93](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0106c93acdad414cf4ac0fa463575cbfaf865d2c))
* register find_breaking_changes MCP tool ([5e89f89](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5e89f89de6bb85002582df6d36eca90fe7f1c555))


### Bug Fixes

* collapse duplicate FQNs in Diff to avoid double-reported changes ([78ce7eb](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/78ce7ebc63b5038293adf95b5354d62876368a1f))
* include BCL refs and accept case-insensitive JSON in baseline loaders ([84b5ec2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/84b5ec28b481473587deaa163d1dbfe376d5e69f))

## [1.7.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.6.0...v1.7.0) (2026-04-29)


### Features

* add get_public_api_surface MCP tool (public + protected API enumeration) ([5f3b3eb](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5f3b3eba366d634815986ec5dc4221eef1f0e925))
* add GetPublicApiSurfaceLogic with public/protected enumeration ([545368e](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/545368eb20b7f8f4dc7b874d02aed60633fd80ed))
* add models for get_public_api_surface output ([0eb5345](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0eb53452d5032ba8ced4080190f60b3073bf7f5e))
* register get_public_api_surface MCP tool ([559626f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/559626ff1423c5e4a9d40c0608d039e47cb3a9f5))


### Bug Fixes

* exclude public-nested-in-internal types and emit parameterised member names ([69282f9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/69282f9d517c0e52a6aa12a162be4ba21769c9be))

## [1.6.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.5.0...v1.6.0) (2026-04-28)


### Features

* add find_disposable_misuse MCP tool (IDisposable / IAsyncDisposable leak detection) ([8306f44](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8306f44eaca64873d344acb05567a72403dbe682))
* add FindDisposableMisuseLogic with two pattern detectors ([751108d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/751108d288947c8cc09c13f084dc62bcb6f114ef))
* add models for find_disposable_misuse output ([f80f9f6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f80f9f6b5b89fbb197c3878443d9c6dacd4da42c))
* register find_disposable_misuse MCP tool ([5cc5bb6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5cc5bb661ec85096ac76266a975ba73d0bd91abf))

## [1.5.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.4.0...v1.5.0) (2026-04-28)


### Features

* add find_async_violations MCP tool (sync-over-async, async void, missing await, fire-and-forget) ([5ac2f1a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5ac2f1adb9861893c940acedfb7959a7b10d36ca))
* add FindAsyncViolationsLogic with six pattern detectors ([0153007](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/015300710a8d93964b766c537bd8d419c1761269))
* add models for find_async_violations output ([b8cf04b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b8cf04be0b10d725cfe1a11cb8e739bad635a2ba))
* register find_async_violations MCP tool ([b336055](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b336055caefb24c1bc2ad5560ef3046c1e756a5e))


### Bug Fixes

* detect .Result on ValueTask&lt;T&gt;; silence MA0002 ToDictionary warnings ([46c5bf1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/46c5bf197cf11beeee7d2110c02d17582060ab21))
* detect GetResult() on ConfiguredValueTaskAwaitable ([bd0890c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/bd0890ce702907f4c3a9531fb284a46c9ceff57d))

## [1.4.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.3.0...v1.4.0) (2026-04-28)


### Features

* add find_uncovered_symbols MCP tool (test-coverage report with risk hotspots) ([983bf57](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/983bf57be6df3288d7ad21c26775a09e33dbdaf1))
* add FindUncoveredSymbolsLogic ([4527259](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4527259fe167b3337f86db667bb95b2a6c6ee3a0))
* add models for find_uncovered_symbols output ([67232e7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/67232e76b9f7269737f35d4c5c965259c762c0e1))
* register find_uncovered_symbols MCP tool ([9ca45d0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9ca45d0b8b3ae705292c9d497cb39626f4b79cc7))


### Bug Fixes

* revert virtual-dispatch propagation; tighten Greeter.Greet test predicate ([14cf42b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/14cf42b6751847a732c549bc368570f5abd4cd33))

## [1.3.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.2.1...v1.3.0) (2026-04-27)


### Features

* add find_tests_for_symbol MCP tool (xUnit/NUnit/MSTest) ([c5252a2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/c5252a2f7940b072493e17d64946938f4b5792d9))
* add FindTestsForSymbolLogic (direct mode) ([1f8cf9a](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/1f8cf9ad03b56161a3f78528a910fcf988f775a8))
* add TestAttributeRecognizer for xUnit/NUnit/MSTest ([d65a763](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/d65a76384d5b2847c8e2bbefa4fd69996820ff73))
* add TestProjectDetector via package-ref pattern scan ([4199cf6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/4199cf685386c2f28e49dc4fc02be66b7c19ba25))
* add transitive mode to FindTestsForSymbolLogic ([41db467](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/41db467c6c166447235237bb14d648aa5c66b400))
* register find_tests_for_symbol MCP tool ([e15213d](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/e15213d7f9ad1a5ae6a36241478ef2ffa4bc8de7))

## [1.2.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.2.0...v1.2.1) (2026-04-26)


### Bug Fixes

* enable manifest mode for release-please and sync version files to 1.2.0 ([03d3a8f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/03d3a8f96d32117eee29f826ed3949cfaf31a6f1))
* enable release-please manifest mode + sync version files to 1.2.0 ([b159d05](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/b159d0517c4ffa60042575d6c761e315e0650eed))

## [1.2.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.7...v1.2.0) (2026-04-25)


### Features

* external-assembly analysis — Phase 1 (Tier 1 + inspect_external_assembly) ([#96](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/96)) ([52b229b](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/52b229baf9e1585d61d2903c3f8b4ceca713b19f))
* external-assembly analysis — Phase 2 (Tier-2 references) ([#98](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/98)) ([a078981](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/a07898114d8e65dd91f312a04de9bccf17d8c215))
* external-assembly analysis — Phase 3 (peek_il) ([#100](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/100)) ([175d9aa](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/175d9aa85ea1f0c352f06d6114a511490051fcaa))


### Performance Improvements

* fix find_callers and find_attribute_usages regressions, add missing benchmarks ([8422cb9](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8422cb91eb977fd63b4574a54110fd984e597a5f))
* skip FindImplementationForInterfaceMember when method names differ ([7d137a3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7d137a34a9cf8ad1b8e7046846800a6a903b5b3e))
* use default ToDisplayString() in FindAttributeUsagesLogic.BuildResults ([f64dee4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/f64dee4513009a3162af546c05aa4ef6591cc8d3))

## [1.1.7](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.6...v1.1.7) (2026-03-30)


### Bug Fixes

* set server.json version to match release-please manifest ([6f35202](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6f35202b7f2e7d37fb1e10f387239b8f91e0aaa6))
* set server.json version to match release-please manifest ([7898409](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/789840973ed3de57fe12e6be2a313b0f99f4b5da))

## [1.1.6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.5...v1.1.6) (2026-03-30)


### Bug Fixes

* reset server.json version for release-please management ([0dad708](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0dad708f1efd42f9f5e78f3b41c9f1827b1a81b6))
* sync server.json version with latest NuGet release ([55b80a8](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/55b80a85982ee13e8a86ceb447d327515d0acd6a))

## [1.1.5](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.4...v1.1.5) (2026-03-29)


### Bug Fixes

* include server.json in release-please version bumps ([3812bb1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/3812bb1c2eef691423c258bd5bb6de112c050f0c))
* include server.json in release-please version bumps ([5598f53](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/5598f5394a4fa7512f2a2303f63b7181bc20eb97))

## [1.1.4](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.3...v1.1.4) (2026-03-29)


### Bug Fixes

* restore test fixtures in release workflows ([6924b03](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/6924b0355eefde8f79ffc635e94aafd24f5a1bf0))
* restore test fixtures in release workflows ([ba8e53c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ba8e53c0e3ea294909a0533597bff23be00bf5e8))

## [1.1.3](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.2...v1.1.3) (2026-03-29)


### Bug Fixes

* add missing DI package reference to test fixture TestLib2 ([33f9279](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/33f92793632257e9648dbd182bc9511f1ca86671))
* add missing DI package reference to test fixture TestLib2 ([9940c1c](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/9940c1c175f685a0b2aa94603947abfd4b23ef3c))

## [1.1.2](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.1...v1.1.2) (2026-03-28)


### Bug Fixes

* add mcp-name to README for MCP registry ownership verification ([679c4e6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/679c4e69f5911af5c5ce547acb4c9a3eebccf38e))
* add mcp-name to README for MCP registry ownership verification ([cb4acdc](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/cb4acdcf296d3f1a0c433e9e7583092c1ede372d))

## [1.1.1](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.1.0...v1.1.1) (2026-03-28)


### Bug Fixes

* correct MCP registry name casing ([7770bbe](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/7770bbe191ce7a30edf17a5055d36b9c1b510d5a))
* correct MCP registry name casing ([ad84450](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/ad844503043fda4a77af9b92c4eab61e3412f28e))

## [1.1.0](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/compare/v1.0.15...v1.1.0) (2026-03-24)


### Features

* add load_solution and unload_solution (fixed) ([745925f](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/745925f10ba251663578e52a490f79fbe190daae))


### Bug Fixes

* address PR [#37](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/issues/37) review feedback for load/unload solution ([cfd0039](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/cfd0039e3f8bc7a916db6161ee6cdbe7040fb02b))
* correct dotnet-version format (10.0.x not net10.0) ([0bb9c27](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/0bb9c27452c2e6c7450b48f1d4654e2cd4db7a96))
* restore test fixture solution before build in CI ([8b155d6](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp/commit/8b155d65251ab48f2a5ae36656ed2402c9d6d03e))
