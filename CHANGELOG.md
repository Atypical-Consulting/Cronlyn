# Changelog

## [0.6.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.5.0...v0.6.0) (2026-12-22)


### Features

* **efcore:** add a job to the DbContext for SaveChanges to store ([#233](https://github.com/Atypical-Consulting/Cronlyn/issues/233)) ([96b070b](https://github.com/Atypical-Consulting/Cronlyn/commit/96b070b0d422b7adcc4c9299066b6d5ec0d3cd61))


### Bug Fixes

* **core:** judge a node by its heartbeat changes, not by its clock ([#219](https://github.com/Atypical-Consulting/Cronlyn/issues/219)) ([#231](https://github.com/Atypical-Consulting/Cronlyn/issues/231)) ([ade757a](https://github.com/Atypical-Consulting/Cronlyn/commit/ade757ad86b178b1955ada0988eea34a75212c04))
* **core:** never run a job on the node's loop ([#234](https://github.com/Atypical-Consulting/Cronlyn/issues/234)) ([bcbf737](https://github.com/Atypical-Consulting/Cronlyn/commit/bcbf7372122b642362fe90c9357b60410162c916))
* **generators:** load in the .NET 10 SDK ([#228](https://github.com/Atypical-Consulting/Cronlyn/issues/228)) ([5a2a6c4](https://github.com/Atypical-Consulting/Cronlyn/commit/5a2a6c4c5f4bfeeaa1d96a1dd9e570321751acd2))

## [0.5.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.4.0...v0.5.0) (2026-12-22)


### Features

* **dashboard:** let a host set the dashboard's stylesheets and theme ([#210](https://github.com/Atypical-Consulting/Cronlyn/issues/210)) ([#211](https://github.com/Atypical-Consulting/Cronlyn/issues/211)) ([5bfb7ec](https://github.com/Atypical-Consulting/Cronlyn/commit/5bfb7ec3b05fdb476314cea2f1144e1e09cf634c))
* **site:** claim the benchmark lead under the landing hero ([#195](https://github.com/Atypical-Consulting/Cronlyn/issues/195)) ([edf252b](https://github.com/Atypical-Consulting/Cronlyn/commit/edf252b4a8f396c2629f59d9c554b28cc09482c8))
* **site:** put Benchmarks back in the top bar, after Compare ([#198](https://github.com/Atypical-Consulting/Cronlyn/issues/198)) ([89e0f10](https://github.com/Atypical-Consulting/Cronlyn/commit/89e0f103089bf3bc35fd69502156613ac9d7e6a9))


### Bug Fixes

* **deps:** raise two vulnerable transitive packages above their advisories ([#203](https://github.com/Atypical-Consulting/Cronlyn/issues/203)) ([1ad11bb](https://github.com/Atypical-Consulting/Cronlyn/commit/1ad11bb7d6cae4ebbe674bd5d38ffa0381ddfad8))
* **site:** stop saying the benchmarks measure memory ([#197](https://github.com/Atypical-Consulting/Cronlyn/issues/197)) ([8642182](https://github.com/Atypical-Consulting/Cronlyn/commit/86421822f1adb068fbb1fbc3ec90c2c1a70085bf))

## [0.4.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.3.0...v0.4.0) (2026-12-09)


### Features

* **core:** add CronlynCron to validate and preview cron expressions ([#167](https://github.com/Atypical-Consulting/Cronlyn/issues/167)) ([#178](https://github.com/Atypical-Consulting/Cronlyn/issues/178)) ([9a6f737](https://github.com/Atypical-Consulting/Cronlyn/commit/9a6f73715f41aa8584e1defc3302acf86dc5d516))
* **core:** expose the current node with ICronlynNode ([#168](https://github.com/Atypical-Consulting/Cronlyn/issues/168)) ([#191](https://github.com/Atypical-Consulting/Cronlyn/issues/191)) ([335320f](https://github.com/Atypical-Consulting/Cronlyn/commit/335320fe67386b51bd915463582f826bb5ea26c2))
* **core:** keep finished executions per job type ([#176](https://github.com/Atypical-Consulting/Cronlyn/issues/176)) ([#189](https://github.com/Atypical-Consulting/Cronlyn/issues/189)) ([089a155](https://github.com/Atypical-Consulting/Cronlyn/commit/089a1550767e1aa3d2d5dcb3bda0dd0d0b63d2dc))
* **core:** let each fan-out branch carry its own idempotency key and tags ([#174](https://github.com/Atypical-Consulting/Cronlyn/issues/174)) ([#187](https://github.com/Atypical-Consulting/Cronlyn/issues/187)) ([af8443a](https://github.com/Atypical-Consulting/Cronlyn/commit/af8443ac5edf94ff99ec20f91677febcbc26246a))
* **core:** make JobBuilder constructible so a job's options can be unit-tested ([#170](https://github.com/Atypical-Consulting/Cronlyn/issues/170)) ([#184](https://github.com/Atypical-Consulting/Cronlyn/issues/184)) ([a8cbaec](https://github.com/Atypical-Consulting/Cronlyn/commit/a8cbaecb55e0fe5ec512a7ec135be992159b0bb9))
* **core:** retry after a list of delays and resolve the retry policy at each failure ([#166](https://github.com/Atypical-Consulting/Cronlyn/issues/166)) ([#190](https://github.com/Atypical-Consulting/Cronlyn/issues/190)) ([bee3977](https://github.com/Atypical-Consulting/Cronlyn/commit/bee39778f141ad2b0803678645564da7d67ac171))
* **core:** run RunOnce once after a restart within the misfire threshold ([#172](https://github.com/Atypical-Consulting/Cronlyn/issues/172)) ([#188](https://github.com/Atypical-Consulting/Cronlyn/issues/188)) ([2880fd6](https://github.com/Atypical-Consulting/Cronlyn/commit/2880fd605404a68ae21a974b2adc92368d4eac52))
* **core:** settle large fan-outs with counters instead of scans ([#175](https://github.com/Atypical-Consulting/Cronlyn/issues/175)) ([#192](https://github.com/Atypical-Consulting/Cronlyn/issues/192)) ([7f8c7a3](https://github.com/Atypical-Consulting/Cronlyn/commit/7f8c7a381f313772b0032e40f68c3d3faa5a89b8))
* **dashboard:** keep the local dashboard next to api keys ([#177](https://github.com/Atypical-Consulting/Cronlyn/issues/177)) ([#183](https://github.com/Atypical-Consulting/Cronlyn/issues/183)) ([94932a7](https://github.com/Atypical-Consulting/Cronlyn/commit/94932a7c22a9519ae8770d62fd62051ae129baea))
* **efcore:** choose the schema of the Cronlyn tables ([#165](https://github.com/Atypical-Consulting/Cronlyn/issues/165)) ([#182](https://github.com/Atypical-Consulting/Cronlyn/issues/182)) ([7e74454](https://github.com/Atypical-Consulting/Cronlyn/commit/7e74454c1e11d6707139b1bd271a6b523e1c23cd))
* **generators:** count a trailing Job once in registration method names ([#171](https://github.com/Atypical-Consulting/Cronlyn/issues/171)) ([#179](https://github.com/Atypical-Consulting/Cronlyn/issues/179)) ([d24c724](https://github.com/Atypical-Consulting/Cronlyn/commit/d24c724086a7fa6f15e41b8aa260c3afd38eebcc))
* **site:** one three-link top bar on every page, the landing included ([#164](https://github.com/Atypical-Consulting/Cronlyn/issues/164)) ([51dc7fd](https://github.com/Atypical-Consulting/Cronlyn/commit/51dc7fddafa9a144e7f616f3e0fdb2b72b81db69))


### Bug Fixes

* **core:** name the generated method without a doubled Job in the not-registered hints ([#181](https://github.com/Atypical-Consulting/Cronlyn/issues/181)) ([#186](https://github.com/Atypical-Consulting/Cronlyn/issues/186)) ([b56a163](https://github.com/Atypical-Consulting/Cronlyn/commit/b56a1632c403d07887c3291eb3d8348bfcbcb4fd))
* **site:** align the docs index tables and compile the tutorial's code ([#162](https://github.com/Atypical-Consulting/Cronlyn/issues/162)) ([8bad333](https://github.com/Atypical-Consulting/Cronlyn/commit/8bad333a5dea568bc35335b01a9f22138b9c49e5))
* **site:** show the nuget.org version in the compare page's Cronlyn column ([#157](https://github.com/Atypical-Consulting/Cronlyn/issues/157)) ([1275bf1](https://github.com/Atypical-Consulting/Cronlyn/commit/1275bf1551fd780a7e25e1bdc7a374ba03e3cbc9))

## [0.3.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.2.0...v0.3.0) (2026-12-06)


### Features

* **api:** trigger a job from a signed webhook ([#76](https://github.com/Atypical-Consulting/Cronlyn/issues/76)) ([0ca01d2](https://github.com/Atypical-Consulting/Cronlyn/commit/0ca01d2f6d66c0833f13889ed1179e3c626ef002))
* **core:** add a per-minute throughput series to the scheduler ([#75](https://github.com/Atypical-Consulting/Cronlyn/issues/75)) ([e8a8475](https://github.com/Atypical-Consulting/Cronlyn/commit/e8a8475b7bf1e147fff078362010510e711df0c1))
* **core:** enqueue a batch of jobs over the HTTP API ([#87](https://github.com/Atypical-Consulting/Cronlyn/issues/87)) ([8c57072](https://github.com/Atypical-Consulting/Cronlyn/commit/8c5707243ea49906119c8feea009dc0e9783578a))
* **core:** send a job's result to another system ([#35](https://github.com/Atypical-Consulting/Cronlyn/issues/35)) ([#40](https://github.com/Atypical-Consulting/Cronlyn/issues/40)) ([aef1efd](https://github.com/Atypical-Consulting/Cronlyn/commit/aef1efd492d2bac55e79c891bdf2e29541b62d57))
* **core:** ship the docs inside the cronlyn package for coding assistants ([#33](https://github.com/Atypical-Consulting/Cronlyn/issues/33)) ([f18a9a7](https://github.com/Atypical-Consulting/Cronlyn/commit/f18a9a7919c6f1a75bed7a02a4f3536b0d5f3e9b))
* **core:** stream job events over the HTTP API ([#91](https://github.com/Atypical-Consulting/Cronlyn/issues/91)) ([fcbeed6](https://github.com/Atypical-Consulting/Cronlyn/commit/fcbeed6ee5270486a639abeae5ee58aeb9d4d2f8))
* **core:** tidy the public API added in 0.3 ([#122](https://github.com/Atypical-Consulting/Cronlyn/issues/122)) ([250af85](https://github.com/Atypical-Consulting/Cronlyn/commit/250af85f8371ec23331169abe7432d697b7055be))
* **core:** trigger a job by polling a source with a durable cursor ([#86](https://github.com/Atypical-Consulting/Cronlyn/issues/86)) ([8f41143](https://github.com/Atypical-Consulting/Cronlyn/commit/8f4114350587c8cb91f4e3f36a87842a427ef16c))
* **core:** trigger a job when a file lands in a folder ([#90](https://github.com/Atypical-Consulting/Cronlyn/issues/90)) ([f57a238](https://github.com/Atypical-Consulting/Cronlyn/commit/f57a2386cc52e3a073e523abdca5e1f473024098))
* **dashboard:** add the dashboard shell with routes, navigation, palette and shared patterns ([#85](https://github.com/Atypical-Consulting/Cronlyn/issues/85)) ([e2aac53](https://github.com/Atypical-Consulting/Cronlyn/commit/e2aac5301fb8d91a17d22c008fe4a6a7e6d4deea))
* **dashboard:** add the factory floor, the 3D queues scene ([#102](https://github.com/Atypical-Consulting/Cronlyn/issues/102)) ([d034241](https://github.com/Atypical-Consulting/Cronlyn/commit/d0342414d669fae6c18046e349b4fc4c4d554ed8))
* **dashboard:** add the llm usage page with spend by job and by model ([#104](https://github.com/Atypical-Consulting/Cronlyn/issues/104)) ([e19f97d](https://github.com/Atypical-Consulting/Cronlyn/commit/e19f97dc69d2c86b9baba1c7e48ce8c94705ed36))
* **dashboard:** add the overview's kpis, throughput and next runs ([#93](https://github.com/Atypical-Consulting/Cronlyn/issues/93)) ([eb5d84c](https://github.com/Atypical-Consulting/Cronlyn/commit/eb5d84cf38783c02e9a3a6e08f275469a155b217))
* **dashboard:** add the queues and workers pages ([#94](https://github.com/Atypical-Consulting/Cronlyn/issues/94)) ([9cacb97](https://github.com/Atypical-Consulting/Cronlyn/commit/9cacb973748ecf2a90b71c4c34bbcace4f26fcee))
* **dashboard:** add the runs and dead letters pages with bulk retry and cancel ([#95](https://github.com/Atypical-Consulting/Cronlyn/issues/95)) ([1122ba0](https://github.com/Atypical-Consulting/Cronlyn/commit/1122ba030af4bde27aaca07ed2f227f4a2f36abc))
* **dashboard:** add the schedules and alerts pages ([#100](https://github.com/Atypical-Consulting/Cronlyn/issues/100)) ([56b51a0](https://github.com/Atypical-Consulting/Cronlyn/commit/56b51a0b993672baf74518e60b31a8538e6a6740))
* **dashboard:** open an execution in a side sheet ([#99](https://github.com/Atypical-Consulting/Cronlyn/issues/99)) ([92cd7a3](https://github.com/Atypical-Consulting/Cronlyn/commit/92cd7a33a1a403d43980bc675493f0cabb3fe602))
* **dashboard:** show a job's health, kpis, why it does not run, schedule and last 48 runs ([#92](https://github.com/Atypical-Consulting/Cronlyn/issues/92)) ([1ef73f6](https://github.com/Atypical-Consulting/Cronlyn/commit/1ef73f6e2db8ab6968f5e20e5bdd504fca3a880f))
* **redis:** stream job events on Redis storage ([#96](https://github.com/Atypical-Consulting/Cronlyn/issues/96)) ([62fba6e](https://github.com/Atypical-Consulting/Cronlyn/commit/62fba6e2f89fbed020fa9dfcff78993cb9e8e340))
* **scripts:** run node.js scripts as jobs ([#88](https://github.com/Atypical-Consulting/Cronlyn/issues/88)) ([587d95a](https://github.com/Atypical-Consulting/Cronlyn/commit/587d95aed1f9bb0cc8c607e8a2f802c5e41c43aa))
* **scripts:** run python scripts as jobs ([#82](https://github.com/Atypical-Consulting/Cronlyn/issues/82)) ([81cb8fa](https://github.com/Atypical-Consulting/Cronlyn/commit/81cb8fa7a6227daf27ec9eab8803436d27fb29b0))
* **site:** add a changelog page and icons to the docs menu ([#32](https://github.com/Atypical-Consulting/Cronlyn/issues/32)) ([1dc18ea](https://github.com/Atypical-Consulting/Cronlyn/commit/1dc18ea7090bbe1b7c534424014981af62119790))
* **site:** add edit links, last-updated dates and llms-full.txt to the docs ([ffcfe75](https://github.com/Atypical-Consulting/Cronlyn/commit/ffcfe751ffa74d9501c2ebb766a88d76dcffbd36))
* **site:** generate an API reference page per public type ([#83](https://github.com/Atypical-Consulting/Cronlyn/issues/83)) ([8ca8889](https://github.com/Atypical-Consulting/Cronlyn/commit/8ca88892d82ef93d842397a2229b7c397097f35c))
* **site:** group the docs menu into sections ([88c6a72](https://github.com/Atypical-Consulting/Cronlyn/commit/88c6a72cb299c3ece529d0923fea2bed6bda7b56))
* **site:** improve search discovery and page titles ([#44](https://github.com/Atypical-Consulting/Cronlyn/issues/44)) ([9e668af](https://github.com/Atypical-Consulting/Cronlyn/commit/9e668af2c0a974f9b9f06c23e9f59a2f6b2c9d8b))
* **site:** shorter docs navigation and readable pages ([#101](https://github.com/Atypical-Consulting/Cronlyn/issues/101)) ([6bfda61](https://github.com/Atypical-Consulting/Cronlyn/commit/6bfda614efbfb63bf61cd7f3ce2f0b2adb4acf18)), closes [#98](https://github.com/Atypical-Consulting/Cronlyn/issues/98)


### Bug Fixes

* **ai:** record llm usage without lost entries or failed attempts ([#115](https://github.com/Atypical-Consulting/Cronlyn/issues/115)) ([6f4c44f](https://github.com/Atypical-Consulting/Cronlyn/commit/6f4c44fd51bd3d1745382156ff885e1c630b8faa))
* **core:** cap a delivery's Retry-After at 1 hour and retry it whatever the job's DoNotRetry list ([#89](https://github.com/Atypical-Consulting/Cronlyn/issues/89)) ([75b5544](https://github.com/Atypical-Consulting/Cronlyn/commit/75b5544c1507e8b1bb5f0e8d85b5a6398f8ef699))
* **core:** count jobs cancelled by CancelPrevious in the throughput series ([#109](https://github.com/Atypical-Consulting/Cronlyn/issues/109)) ([59c4283](https://github.com/Atypical-Consulting/Cronlyn/commit/59c42832606ab4533862c84c0e5e9670feb89322))
* **core:** create one RunOnce catch-up, end after-completion intervals at EndAt and keep daily intervals on time after DST ([#131](https://github.com/Atypical-Consulting/Cronlyn/issues/131)) ([4b5b264](https://github.com/Atypical-Consulting/Cronlyn/commit/4b5b264617784461ae948b39b47c8621df433d29))
* **core:** keep a dead-lettered attempt's event after a replay ([#110](https://github.com/Atypical-Consulting/Cronlyn/issues/110)) ([2138735](https://github.com/Atypical-Consulting/Cronlyn/commit/2138735d2a2e7a0045f9ebe466c27692a1390d78))
* **core:** keep the log lines of a refused flush for the next one ([#136](https://github.com/Atypical-Consulting/Cronlyn/issues/136)) ([8a655f1](https://github.com/Atypical-Consulting/Cronlyn/commit/8a655f11c2e8766a4076201e634c1a585060a7d3))
* **core:** keep the node's run tracking, heartbeat and outcomes sound under storage faults ([#127](https://github.com/Atypical-Consulting/Cronlyn/issues/127)) ([6a534e2](https://github.com/Atypical-Consulting/Cronlyn/commit/6a534e2089cf84a042dbc27d295b13cbcb97fdf7))
* **core:** let the calls made at once in one EF Core scope take turns on its DbContext ([#145](https://github.com/Atypical-Consulting/Cronlyn/issues/145)) ([001436f](https://github.com/Atypical-Consulting/Cronlyn/commit/001436ff7cdb475ef4724a3fa84609537618072f))
* **core:** never arm a wait's poll past its deadline ([#81](https://github.com/Atypical-Consulting/Cronlyn/issues/81)) ([767a8af](https://github.com/Atypical-Consulting/Cronlyn/commit/767a8afc8f0d58ea042256ffa0bf5b70c026eb8e)), closes [#45](https://github.com/Atypical-Consulting/Cronlyn/issues/45)
* **core:** never run a file twice after its job is purged ([#106](https://github.com/Atypical-Consulting/Cronlyn/issues/106)) ([8cd5233](https://github.com/Atypical-Consulting/Cronlyn/commit/8cd5233ed2c0a1f69d01577e91c5b77d3a8eeea0))
* **core:** publish an alert retry time only after its timer is armed ([#42](https://github.com/Atypical-Consulting/Cronlyn/issues/42)) ([#43](https://github.com/Atypical-Consulting/Cronlyn/issues/43)) ([b44e15a](https://github.com/Atypical-Consulting/Cronlyn/commit/b44e15a6e91e389a66f7c070a5e3fc4e9823cdcd))
* **core:** refuse payload edits on result delivery jobs ([#103](https://github.com/Atypical-Consulting/Cronlyn/issues/103)) ([0928628](https://github.com/Atypical-Consulting/Cronlyn/commit/092862846646a91b696d20b0855d3e2ed903637d))
* **core:** settle a fan-out whose last branch ends without running ([#135](https://github.com/Atypical-Consulting/Cronlyn/issues/135)) ([a232618](https://github.com/Atypical-Consulting/Cronlyn/commit/a232618427600a3cd9d6ee1e2a7ab17ee3ed3d13))
* **core:** stop the host with the storage down and keep DST and retry noise out of previews, backfills and run logs ([#142](https://github.com/Atypical-Consulting/Cronlyn/issues/142)) ([21561d5](https://github.com/Atypical-Consulting/Cronlyn/commit/21561d5442f9ede5b348f2c7c3ee185804cd9885))
* **dashboard:** apply tenant rules to the dashboard's read checks ([#108](https://github.com/Atypical-Consulting/Cronlyn/issues/108)) ([8c71627](https://github.com/Atypical-Consulting/Cronlyn/commit/8c716277eda6fba18a406a10f3f3ed56a245d987))
* **dashboard:** cleanup lot before 0.3.0 ([#111](https://github.com/Atypical-Consulting/Cronlyn/issues/111)) ([70b031d](https://github.com/Atypical-Consulting/Cronlyn/commit/70b031d18d1978780e746ec95fcd36b2e4094efa))
* **dashboard:** keep crates flowing on the factory floor at the shipped rate ([#120](https://github.com/Atypical-Consulting/Cronlyn/issues/120)) ([32d8293](https://github.com/Atypical-Consulting/Cronlyn/commit/32d8293a2709565b5e6a8f8ecb0dbb50b18a5a4a))
* **dashboard:** keep every page inside its width from phone to wide screen ([#124](https://github.com/Atypical-Consulting/Cronlyn/issues/124)) ([591154f](https://github.com/Atypical-Consulting/Cronlyn/commit/591154f0e262f99f9686053e727b8ddddfdb501e))
* **dashboard:** match the mock on runs, job, LLM usage, queues, workers and audit pages ([#130](https://github.com/Atypical-Consulting/Cronlyn/issues/130)) ([a058ba4](https://github.com/Atypical-Consulting/Cronlyn/commit/a058ba4a218647e4d535327fd6e5e4d3c7c165a2))
* **dashboard:** meet WCAG 2.2 AA contrast, target size and names ([#138](https://github.com/Atypical-Consulting/Cronlyn/issues/138)) ([e29826c](https://github.com/Atypical-Consulting/Cronlyn/commit/e29826c6311575852808a4110db7c9ad280660e8))
* **dashboard:** offer the api and webhook sources in the audit filter ([94e4c56](https://github.com/Atypical-Consulting/Cronlyn/commit/94e4c56c0973916e67a1737b829e6f29e75d4264))
* **dashboard:** settle the factory floor's review findings ([#114](https://github.com/Atypical-Consulting/Cronlyn/issues/114)) ([b0df700](https://github.com/Atypical-Consulting/Cronlyn/commit/b0df700d33ebc7751bb6d1058b03595075be883f))
* **dashboard:** show the floor's tray and shipping labels before the first pallet ([#155](https://github.com/Atypical-Consulting/Cronlyn/issues/155)) ([793d7e9](https://github.com/Atypical-Consulting/Cronlyn/commit/793d7e931bec2d533cad7b1752735b550ec970fc))
* **dashboard:** show the Overview in the site and demo screenshots ([#133](https://github.com/Atypical-Consulting/Cronlyn/issues/133)) ([7a7a97d](https://github.com/Atypical-Consulting/Cronlyn/commit/7a7a97d3366ffe5e141167af00ecf71cf853ed9b))
* **efcore:** free the idempotency key of a lost occurrence race and serialize overlap checks ([#128](https://github.com/Atypical-Consulting/Cronlyn/issues/128)) ([7fb0e1d](https://github.com/Atypical-Consulting/Cronlyn/commit/7fb0e1d383952d50d9c5c66b5e6bb8abebf8a873))
* **efcore:** keep concurrent sql server claims from skipping claimable jobs ([#84](https://github.com/Atypical-Consulting/Cronlyn/issues/84)) ([9b945d9](https://github.com/Atypical-Consulting/Cronlyn/commit/9b945d9e72f8cde829bcac3d709567fbe71f9b1c)), closes [#48](https://github.com/Atypical-Consulting/Cronlyn/issues/48)
* **efcore:** keep the key races Cronlyn handles out of the error logs ([#147](https://github.com/Atypical-Consulting/Cronlyn/issues/147)) ([ea866ef](https://github.com/Atypical-Consulting/Cronlyn/commit/ea866efa9cc0018505c45c9b2460414e20046dfe))
* **generators:** register record jobs and report clashing registration methods ([#137](https://github.com/Atypical-Consulting/Cronlyn/issues/137)) ([19b6187](https://github.com/Atypical-Consulting/Cronlyn/commit/19b618754c838d249070699c725ae8d5d16bc26c))
* **mcp:** match tool argument names exactly ([#121](https://github.com/Atypical-Consulting/Cronlyn/issues/121)) ([4d92713](https://github.com/Atypical-Consulting/Cronlyn/commit/4d927137c029adbef93f9fcd42006c199bfa9841))
* **redis:** keep reading job changes past a short page ([#105](https://github.com/Atypical-Consulting/Cronlyn/issues/105)) ([d96c762](https://github.com/Atypical-Consulting/Cronlyn/commit/d96c76205e48d24eb89f6f30adb4610f5dad841b))
* **site:** show the latest nuget.org version and link to the package ([#30](https://github.com/Atypical-Consulting/Cronlyn/issues/30)) ([7c0a436](https://github.com/Atypical-Consulting/Cronlyn/commit/7c0a4369a261ea0fe8e838e52c48adcd33fc5260))
* **site:** size the architecture frame to its document, without a scrollbar ([#46](https://github.com/Atypical-Consulting/Cronlyn/issues/46)) ([86c0e23](https://github.com/Atypical-Consulting/Cronlyn/commit/86c0e2386403c6f5b07f67023001d31b6e067bf2))
* **site:** state TickerQ's licence history as nuget.org and LICENSING.md give it ([#73](https://github.com/Atypical-Consulting/Cronlyn/issues/73)) ([22a619d](https://github.com/Atypical-Consulting/Cronlyn/commit/22a619d506f31b39720f7553d52edfe61925e500))
* **workflows:** expire finished workflow and fan-out state ([#134](https://github.com/Atypical-Consulting/Cronlyn/issues/134)) ([72e7229](https://github.com/Atypical-Consulting/Cronlyn/commit/72e72297f829c97430133333bf79680343b9e2e3))


### Performance Improvements

* **core:** read throughput buckets without storing a zero counter for each ([#146](https://github.com/Atypical-Consulting/Cronlyn/issues/146)) ([0e5c1ee](https://github.com/Atypical-Consulting/Cronlyn/commit/0e5c1eee490194a291f890d0b31203e284373b7e))
* **redis:** bound the acquire, promote and expire scripts ([#125](https://github.com/Atypical-Consulting/Cronlyn/issues/125)) ([eae3881](https://github.com/Atypical-Consulting/Cronlyn/commit/eae388161dc3ea3d51f148390bc063e9b3a2c9ed))
* **redis:** bound the purge script ([#144](https://github.com/Atypical-Consulting/Cronlyn/issues/144)) ([627678b](https://github.com/Atypical-Consulting/Cronlyn/commit/627678b1522f8434c68bab6e6d30a435c5e8e56d))

## [0.2.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.1.0...v0.2.0) (2026-12-05)


### ⚠ BREAKING CHANGES

* **core:** several recurring jobs per job, schedule kinds, calendars and overlap policies ([#23](https://github.com/Atypical-Consulting/Cronlyn/issues/23))
* **mcp:** schedule recurring jobs with a schedule and a recurring job name, and add list_recurring_jobs and remove_recurring_job
* **core:** ScheduleRecurringAsync and UpdateRecurringAsync are removed (use AddOrUpdateRecurringAsync); RecurringJob loses Cron, TimeZone, CodeCron and CodeTimeZone (use Schedule); the recurring parameters are renamed recurringJobName; DiagnosisCheck.Holiday becomes CalendarSkipped; MCP schedule_job takes schedule and recurringJobName instead of cron and timeZone, and get_job returns schedule; startup no longer removes recurring jobs created at runtime; the next EF Core migration adds the recurring job columns and indexes and the jobs Overlap column, and locks.Name grows to 250 characters.
* **core:** add pending job updates, waits, health, pause reasons, delegate jobs and queues per node
* **dashboard:** PauseRecurringAsync and PauseQueueAsync take an optional reason before the cancellation token; QueueStatus gains PauseReason, PausedBy and PausedAt; EF Core apps need a migration for the new columns.
* **core:** the storage layer (IJobStorage and its records), the job registry and the DI plumbing are internal; the dashboard components moved to Cronlyn.Dashboard.Internal.
* **core:** CRN-MCP-* codes are renamed CRN-FORBIDDEN, CRN-RATE-LIMITED, CRN-APPROVAL-INVALID and CRN-JOB-NOT-EXPOSED; input errors throw CronlynException instead of ArgumentException or InvalidOperationException.
* **core:** AddCronlynDashboard() becomes cronlyn.AddDashboard(), Security(...) becomes AddSecurity(...), MCP options move into AddSecurity and AddMcp; Map* methods take a path parameter.
* **core:** CancelAsync returns CancelResult, RetryAsync returns bool, DiagnoseAsync(JobId) returns null for an unknown job.
* **core:** RetryFilter is replaced by JobFilter, GetExecutionsAsync by the paged QueryJobsAsync, and bulk calls page with a cursor.
* **core:** Debounce = true without IdempotencyKey throws instead of being ignored.
* **core:** fluent JobBuilder options are generic extension methods (binary break).

### Features

* **api:** add the Cronlyn.Api HTTP API, the UseApi remote client and operations tools ([#22](https://github.com/Atypical-Consulting/Cronlyn/issues/22)) ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **api:** filter and schedule jobs by tag, and return run reports from get_job ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **api:** manage recurring jobs over the http api and the remote client ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** add alerts to Slack, Microsoft Teams and signed webhooks for failing, slow, missed-deadline and no-recent-success jobs, deduplicated across nodes ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** add enqueue filters, job events, tags, run reports and alerts ([#19](https://github.com/Atypical-Consulting/Cronlyn/issues/19)) ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** add pending job updates, waits, health, pause reasons, delegate jobs and queues per node ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **core:** add run reports (JobContext.Summary and SetMetric), saved with the attempt and redacted ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** add start delay, running, misfired, oldest due age, storage duration and alert metrics, and storage spans ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** give every remote and input error a code of CronlynErrorCodes ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** keep the payload type through fluent job options ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** query and change jobs in bulk with JobFilter ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** register features with Add* and set agent policies in AddSecurity ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** report failing, slow and late jobs in the scheduler health ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **core:** reshape the public API for 0.2.0 ([#16](https://github.com/Atypical-Consulting/Cronlyn/issues/16)) ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** return what CancelAsync, RetryAsync and DiagnoseAsync did ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **core:** several recurring jobs per job, schedule kinds, calendars and overlap policies ([#23](https://github.com/Atypical-Consulting/Cronlyn/issues/23)) ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** ship every package for .NET 10 as well as .NET 11 ([#13](https://github.com/Atypical-Consulting/Cronlyn/issues/13)) ([03b7d5e](https://github.com/Atypical-Consulting/Cronlyn/commit/03b7d5e18a31013a2279d82d43e246eb60030e52))
* **dashboard:** add needs attention, pause reasons and run again ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **dashboard:** search by tag, show run reports, health and alert panels, and send a test alert ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **dashboard:** show and manage several recurring jobs per job ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **efcore:** register the application's DbContext with AddDbContextPool ([#18](https://github.com/Atypical-Consulting/Cronlyn/issues/18)) ([fe8e86e](https://github.com/Atypical-Consulting/Cronlyn/commit/fe8e86ee5b2070bbdef759153ca4ea1a31a74ec8))
* **efcore:** store several recurring jobs per job with claims, calendars and overlap policies ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **efcore:** store tags in a job_tags table, with a binary collation on SQL Server and MySQL so tags that differ only by case stay different ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **generators:** check H, L, W and # cron forms, RecurringSchedule crons and recurring payloads ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **mcp:** add update, trigger, cancel, job type, queue, node and health tools ([3826738](https://github.com/Atypical-Consulting/Cronlyn/commit/382673845782d0db6a2f508593a08fbbc33cec90))
* **mcp:** filter and schedule jobs by tag, and return run reports from get_job ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **mcp:** schedule recurring jobs with a schedule and a recurring job name, and add list_recurring_jobs and remove_recurring_job ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **redis:** store several recurring jobs per job with claims and overlap policies ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **redis:** store tags in one sorted set per tag pair ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **templates:** register the worker's DbContext with AddDbContextPool ([fe8e86e](https://github.com/Atypical-Consulting/Cronlyn/commit/fe8e86ee5b2070bbdef759153ca4ea1a31a74ec8))


### Bug Fixes

* **core:** arm the outcome retry before logging OutcomeNotRecorded so a node never misses it ([9755e86](https://github.com/Atypical-Consulting/Cronlyn/commit/9755e8675dd45a8fc4d8f7be587ac672a21ef5e6))
* **core:** judge job health on every recurring job of a job type ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** leave NotDueYet out of the diagnosis of a postponed execution ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **core:** refuse Debounce without an idempotency key ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **dashboard:** never turn an interval schedule into a cron ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))
* **dashboard:** render the dashboard's own reconnect dialog ([#24](https://github.com/Atypical-Consulting/Cronlyn/issues/24)) ([ea86b2c](https://github.com/Atypical-Consulting/Cronlyn/commit/ea86b2c7d7e8cc947ab3376e5564703a4d987cb3))
* **dashboard:** stop the top bar saying live while disconnected ([ea86b2c](https://github.com/Atypical-Consulting/Cronlyn/commit/ea86b2c7d7e8cc947ab3376e5564703a4d987cb3))
* **mcp:** let every tool that changes something require approval ([0469679](https://github.com/Atypical-Consulting/Cronlyn/commit/046967972db216c073e6aa197765bcfc4754b3de))
* **redis:** track the waiting jobs 0.1 wrote so CancelPrevious cancels them ([7b2eecc](https://github.com/Atypical-Consulting/Cronlyn/commit/7b2eecc8131384538a007e0517c0f319e646532a))


### Performance Improvements

* **core:** read the paused queues once per poll, not at every cycle ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **core:** stop allocating a closure per candidate in the in-memory claim ([#29](https://github.com/Atypical-Consulting/Cronlyn/issues/29)) ([d9a42b2](https://github.com/Atypical-Consulting/Cronlyn/commit/d9a42b2241d23ef3d0517584ee1dbec768db0934))
* **core:** wake a node to a claim alone after an enqueue ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** claim the locked jobs and insert their attempts in one command ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** enqueue a job without keys or tenant outside a transaction ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** read a queue's tenants only when its claim finds nothing ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** read claim candidates in one statement, every tenant at once ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* **efcore:** read table and column names from the model once per model ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))
* speed up the claim, enqueue and wake-up paths ([#17](https://github.com/Atypical-Consulting/Cronlyn/issues/17)) ([1847093](https://github.com/Atypical-Consulting/Cronlyn/commit/18470939c8853349ebb23451688670f154609eb0))

## [0.1.0](https://github.com/Atypical-Consulting/Cronlyn/compare/v0.1.0-preview.0...v0.1.0) (2026-12-05)


### ⚠ BREAKING CHANGES

* **core:** CronlynAIExtensions.RateLimitKey and CronlynAIExtensions.Keys.RateLimitKey are removed from Cronlyn.AI. Calls to job.RateLimitKey(...) still compile: they now bind to JobBuilder<TPayload>.
* **core:** IJobStorage gains approval queries and cost reservation members; EF Core apps need a migration for the approvals table.
* **core:** IJobStorage has four new members that custom storages must implement, and EF Core apps need a migration for the approvals table. Approval requests created by earlier previews are not carried over.
* **core:** AdminPolicy, ViewerPolicy, GrantWrite, GrantDelete and ApproverRole are replaced by cronlyn.Security (see docs/security.md).
* **core:** CronlynDashboardOptions.AdminPolicy and ViewerPolicy, the MapCronlynDashboard configure overload, CronlynMcpOptions.GrantWrite, GrantDelete and ApproverRole, McpPermissions, ApprovalRequest.ApproverRole, NewApprovalRequest.ApproverRole and the approverRole parameter of WaitForApprovalAsync are removed. Map roles, scopes or claims to permissions with cronlyn.Security(...); see "Migrating from earlier previews" in docs/security.md.

### Features

* **ai:** record the estimated cost of each llm attempt and the daily spend ([6b640db](https://github.com/Atypical-Consulting/Cronlyn/commit/6b640dbc1e2af7eb2d899ad3410f4e3184be7272))
* **aspire:** add the Cronlyn.Aspire.Hosting package ([7c3cfae](https://github.com/Atypical-Consulting/Cronlyn/commit/7c3cfaeb78eee158b8229a0617a8a45726fdd3fd))
* **core:** answer why a job did not run ([e18bc7d](https://github.com/Atypical-Consulting/Cronlyn/commit/e18bc7de824b578cf6c3ec95cb438e14a536cbfc))
* **core:** backfill a past range of a recurring job ([46ee74b](https://github.com/Atypical-Consulting/Cronlyn/commit/46ee74b5c15afd370a3f71bdc3e077f45cf0e495))
* **core:** debounce enqueues on an idempotency key ([ba6573e](https://github.com/Atypical-Consulting/Cronlyn/commit/ba6573ee5692c65c64c6374b9a72ae6e0f8591f6))
* **core:** hide job payloads from users without jobs:write ([6b83e38](https://github.com/Atypical-Consulting/Cronlyn/commit/6b83e38f75b56a8077218941e0037e29b0f97853))
* **core:** merge rate limits, queue pause, debounce, diagnosis, payload hiding, MCP cap, holidays and backfill ([9ed339b](https://github.com/Atypical-Consulting/Cronlyn/commit/9ed339b4275606bd66e97adbbe476ffb53b6373f))
* **core:** merge security hardening, paged approvals and atomic cost reservation ([a7a0123](https://github.com/Atypical-Consulting/Cronlyn/commit/a7a0123e749bb751031ca71e0fd42ed0f9bfcf3e))
* **core:** merge unified permissions for the dashboard and MCP ([35fe58f](https://github.com/Atypical-Consulting/Cronlyn/commit/35fe58ff9a988ac19f501ca9a7c0d1a40d94253e))
* **core:** pause and resume a whole queue ([ba4c2cd](https://github.com/Atypical-Consulting/Cronlyn/commit/ba4c2cdff9c9bb795a05bee1fa95ae7f73bf12a8))
* **core:** rate limit any job per time window, optionally per key ([23c0b32](https://github.com/Atypical-Consulting/Cronlyn/commit/23c0b323ad99dddac8c8caff2cc09ecc00d096a4))
* **core:** share the workers of a queue round-robin between tenants ([92ce9fe](https://github.com/Atypical-Consulting/Cronlyn/commit/92ce9fe3eef02ecb986d4587a8c2633ae290f5cb))
* **core:** skip recurring jobs on holiday dates and shared calendars ([78c318e](https://github.com/Atypical-Consulting/Cronlyn/commit/78c318ee1e98acb7411c18e55c96f1e5babb4e6e))
* **core:** store approvals in storage, enforce four-eyes and redact exceptions ([78d0f7f](https://github.com/Atypical-Consulting/Cronlyn/commit/78d0f7f3707340721b069dd35e70fc808b98849a))
* **core:** store fan-out branches atomically and cancel a whole fan-out ([51d4fcc](https://github.com/Atypical-Consulting/Cronlyn/commit/51d4fccd69135bf60b8135f4694a384f22df5be3))
* **core:** unify dashboard and MCP permissions ([a4ecbf5](https://github.com/Atypical-Consulting/Cronlyn/commit/a4ecbf5f8bce0568798d999d6de31be2a69d1556))
* **dashboard:** apply the brand and rework every page (wip) ([792b9bf](https://github.com/Atypical-Consulting/Cronlyn/commit/792b9bf7dfffab9369ba8fd34a74947d34d6ef47))
* **dashboard:** finish the brand redesign of every page ([d485131](https://github.com/Atypical-Consulting/Cronlyn/commit/d4851317a7db71f168c84ed4a75c6bcf9ba1af29))
* **dashboard:** merge the impeccable redesign, dark mode and LLM cost ([4b7ef30](https://github.com/Atypical-Consulting/Cronlyn/commit/4b7ef30111aa74ace9b0a8e12e4a77da99250a9f))
* **demo:** add a container image, a compose file and a dev container ([02eaca6](https://github.com/Atypical-Consulting/Cronlyn/commit/02eaca657928d992744d34e1a4dd6c338d68af8d))
* **demo:** add an opt-in switch that trusts non-local visitors ([e029daa](https://github.com/Atypical-Consulting/Cronlyn/commit/e029daad22760ebabc62fda05bbb813badcb929c))
* **demo:** merge the container image, compose file and dev container ([843deec](https://github.com/Atypical-Consulting/Cronlyn/commit/843deecc16da4950993f8beb3a49bb154c2b6c32))
* **mcp:** cap the changes each caller makes per minute ([1cc6623](https://github.com/Atypical-Consulting/Cronlyn/commit/1cc66230ea217c0ff3ca89d88b7ddebfa0734a9f))
* merge Redis Cluster, Aspire hosting, atomic batches, workflow versions and tenant fairness ([2cb9a49](https://github.com/Atypical-Consulting/Cronlyn/commit/2cb9a49efdc779585ec2a5dc4f96ab5f1b78e7b0))
* **redis:** support Redis Cluster, Sentinel and TLS ([e7e4476](https://github.com/Atypical-Consulting/Cronlyn/commit/e7e44768830dca62f4c2524a238bc5cdeb0d1774))
* **site:** follow the system theme on the landing and fit its demos on phones ([7c9387c](https://github.com/Atypical-Consulting/Cronlyn/commit/7c9387c42c150360d3108815521a5fd9f7a8c093))
* **site:** merge the impeccable pass on the marketing site ([e760162](https://github.com/Atypical-Consulting/Cronlyn/commit/e760162256bc7fe15a174e9f8cb247ccc66476c7))
* **site:** redesign the compare matrix, docs navigation and benchmarks ([508dba8](https://github.com/Atypical-Consulting/Cronlyn/commit/508dba87e929b6de6967f4c05c9325bf8022568d))
* **workflows:** version durable workflows ([871c7b1](https://github.com/Atypical-Consulting/Cronlyn/commit/871c7b18e30c9224de4820d634209e24890973c1))


### Bug Fixes

* **ai:** reserve the llm cost atomically and submit one batch per window ([fc22691](https://github.com/Atypical-Consulting/Cronlyn/commit/fc22691ef952c5cef7b23efaee14f6d3915de0fd))
* **ai:** wait at least 1 second after a 429 whose retry-after has elapsed ([c220ae8](https://github.com/Atypical-Consulting/Cronlyn/commit/c220ae888563d3da08abd8e7bc967017b309484e))
* **core:** cancel a fan-out's waiting branches before its running ones ([3b991e3](https://github.com/Atypical-Consulting/Cronlyn/commit/3b991e39751a7e1288ef82bcfe12bb1022dff3c8))
* **core:** keep WaitUntilIdleAsync waiting when a job finishes during its cycle ([e8c6044](https://github.com/Atypical-Consulting/Cronlyn/commit/e8c6044d61aab0d9bbffe6a12d51e6d8e5d87d47))
* **core:** merge security review fixes ([c91acbb](https://github.com/Atypical-Consulting/Cronlyn/commit/c91acbbadb2feb3a868a55f2e9e83525e073befc))
* **core:** merge the WaitUntilIdleAsync early-return fix and deterministic scheduler tests ([fbf8597](https://github.com/Atypical-Consulting/Cronlyn/commit/fbf859767458257694d3c86d7dfe98f8f67ba945))
* **core:** redact json, url, jwt, cloud and cronlyn secrets and explained attempts ([6854bb9](https://github.com/Atypical-Consulting/Cronlyn/commit/6854bb9b925ca852598566b5d7ad8a47361a1891))
* **core:** register a node before its start returns ([7672627](https://github.com/Atypical-Consulting/Cronlyn/commit/767262746acc0717fa8668617f291ac1e096e31e))
* **core:** specify which job deduplicates and which node a released job keeps ([eae45ee](https://github.com/Atypical-Consulting/Cronlyn/commit/eae45ee9680e9f66ce69412479635fcbf8f240cc))
* **dashboard:** apply authorize rules to the audit page and retry-all count, harden local-only ([2d4a616](https://github.com/Atypical-Consulting/Cronlyn/commit/2d4a61665ac0c15beef9da84e43bff859c01444d))
* **dashboard:** draw select arrows at the inputs' inset instead of the right edge ([7d9f4b5](https://github.com/Atypical-Consulting/Cronlyn/commit/7d9f4b578482da61f1ccb8d630d6e0b91c3e12ad))
* **dashboard:** lay queue controls on one line and keep spaces in labels ([9f9dcc3](https://github.com/Atypical-Consulting/Cronlyn/commit/9f9dcc3180b494ac01cd937a09e645c822ae3c33))
* **dashboard:** revalidate circuit users and batch audit lookups ([d53948c](https://github.com/Atypical-Consulting/Cronlyn/commit/d53948c6c827ad1283dac37f5d9c275175209bc5))
* **demo:** merge the demo migration to cronlyn.Security ([cdb2775](https://github.com/Atypical-Consulting/Cronlyn/commit/cdb27751571768e4d93dae55321a9bd96122dcd1))
* **demo:** migrate to cronlyn.Security ([2b81ad5](https://github.com/Atypical-Consulting/Cronlyn/commit/2b81ad56ce509ed6090505391c1a64fad769ce87))
* **mcp:** accept api keys only on the mcp endpoint and make approvals single-use ([d0e1e53](https://github.com/Atypical-Consulting/Cronlyn/commit/d0e1e538e6567a19e5fd721a65e7339140f542b3))
* **mcp:** bind an approval to the exact call and page approvals and replays ([1cd8efb](https://github.com/Atypical-Consulting/Cronlyn/commit/1cd8efb45d8fb274b90a6d59d4bc0fc8a70bb829))
* **site:** escape an apostrophe that broke the landing script ([159b9c0](https://github.com/Atypical-Consulting/Cronlyn/commit/159b9c0cf88437f35fd5872a9191ee083180205d))
* **site:** give the architecture render a favicon and wrap the MCP snippet ([2118cfd](https://github.com/Atypical-Consulting/Cronlyn/commit/2118cfd2d706ca75d53a23d0a72cb98022e04a74))
* **site:** keep ligatures off in docs code blocks ([68c7f68](https://github.com/Atypical-Consulting/Cronlyn/commit/68c7f6805a1e22289ac6a82422d8093e39afa738))


### Performance Improvements

* **core:** claim as many jobs as there are free workers in one call ([77f5d74](https://github.com/Atypical-Consulting/Cronlyn/commit/77f5d74268377bd745f3f8339728ee0dbdda78d2))
* **core:** use the regex source generator for every constant pattern ([d0c7972](https://github.com/Atypical-Consulting/Cronlyn/commit/d0c79725568156f5b3b78207617882886dcc05b3))
* **efcore:** claim due jobs in batches with skip-locked reads ([32237e3](https://github.com/Atypical-Consulting/Cronlyn/commit/32237e36a7f51d4a75b37044a61a8ab139f66af2))
* merge batch claiming, skip-locked claims and per-job limit locks ([be47d76](https://github.com/Atypical-Consulting/Cronlyn/commit/be47d767d0b447c3277b708c87de76f232c37f98))
* **redis:** claim in batches and hold key-blocked jobs aside ([3b5437f](https://github.com/Atypical-Consulting/Cronlyn/commit/3b5437f9b1d7fe462b79e5f5e661e96e29b2a86b))
* **workflows:** back off fan-in rechecks ([18f791e](https://github.com/Atypical-Consulting/Cronlyn/commit/18f791ead9e417305b22f911e8959a587ef9317b))
