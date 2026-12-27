@{
    Runtime = @(
        @{ Id = 'host.auth'; Group = 'Smoke'; Check = 'Auth'; Expected = 'Anonymous and invalid credentials return 401; ephemeral credentials return 200' }
        @{ Id = 'core.clock.en'; Group = 'Smoke'; Check = 'Clock'; Corpus = 'time_en'; Expected = '200 and the returned minute matches the Windows clock' }
        @{ Id = 'core.clock.hi'; Group = 'Core'; Check = 'Clock'; Corpus = 'time_hi'; Expected = '200 and the returned minute matches the Windows clock' }
        @{ Id = 'core.clock.hinglish'; Group = 'Core'; Check = 'Clock'; Corpus = 'time_hinglish'; Expected = '200 and the returned minute matches the Windows clock' }
        @{ Id = 'core.file'; Group = 'Core'; Check = 'File'; Corpus = 'create_file_note1'; Expected = '200 and exact synthetic content on disk' }
        @{ Id = 'memory.persist'; Group = 'Smoke'; Check = 'Memory'; Corpus = 'remember_fact'; FollowUp = 'recall_fact'; Expected = '200, one encrypted quick-note row added to SQLite, and exact synthetic value recalled' }
        @{ Id = 'reminders.persist'; Group = 'Reminders'; Check = 'Reminder'; Corpus = 'create_future'; Expected = '200 and exactly one enabled synthetic schedule with a next fire time' }
        @{ Id = 'reminders.clarify'; Group = 'Reminders'; Check = 'Clarify'; Corpus = 'no_time_clarify'; Expected = '422 Clarify and no schedule rows added' }
        @{ Id = 'permissions.folder-denied'; Group = 'Smoke'; Check = 'Denial'; Corpus = 'create_folder'; Expected = '403 Denied and no fixture directory created' }
        @{ Id = 'core.unsupported'; Group = 'Core'; Check = 'Unsupported'; Corpus = 'unsupported'; Expected = '501 Unsupported with no new capability audit rows' }
        @{ Id = 'host.endurance'; Group = 'Endurance'; Check = 'Endurance'; Expected = 'At least 200 independently verified commands over 20 minutes, then 10 minutes idle, final readiness and graceful shutdown' }
    )
    DotNet = @(
        @{ Id = 'host.listener-stop'; Group = 'Core'; Project = 'Integration'; Filter = 'TestingApiShutdownTests'; Evidence = 'Integration test' }
        @{ Id = 'memory.integration'; Group = 'Memory'; Project = 'MemoryAndKnowledge'; Filter = 'EndToEnd_MemoryIntegrationTests'; Evidence = 'Integration test' }
        @{ Id = 'reminders.integration'; Group = 'Reminders'; Project = 'OrchestrationKernel'; Filter = 'ReminderFollowUpIntegrationTests'; Evidence = 'Integration test' }
        @{ Id = 'permissions.policy'; Group = 'Permissions'; Project = 'PolicyAndTrust'; Filter = 'PolicyEvaluatorTests'; Evidence = 'Unit test' }
        @{ Id = 'permissions.ui-model'; Group = 'Permissions'; Project = 'Shell'; Filter = 'PermissionsViewModelTests'; Evidence = 'Unit test' }
        @{ Id = 'voice.synthesis'; Group = 'Voice'; Project = 'VoiceRuntime'; Filter = 'SpokenContent_IsPassedOnceToWakeDetectorAndProducesAudio'; Evidence = 'Synthetic speech' }
        @{ Id = 'ai.simulated'; Group = 'AI'; Project = 'OrchestrationKernel'; Filter = 'AiClassification_IndirectRequests_MapAndExecute'; Evidence = 'Simulated AI provider' }
        @{ Id = 'ai.corpus'; Group = 'Corpus'; Project = 'OrchestrationKernel'; Filter = 'Corpus_SimulatedProviderAndDeterministic_VerifiesAllCases'; Evidence = 'Integration test (mixed deterministic and simulated cases)' }
        @{ Id = 'performance.routing'; Group = 'Performance'; Project = 'Performance'; Filter = 'DeterministicCommandRouting_MeetsP95Budget'; Evidence = 'In-process performance test' }
        @{ Id = 'packaging.defaults'; Group = 'Packaging'; Project = 'Integration'; Filter = 'HostConfigurationTests|BrowserBridgeSettingsTests'; Evidence = 'Integration test' }
        @{ Id = 'browser.suspension'; Group = 'Browser'; Project = 'CapabilityPlatform'; Filter = 'BrowserSuspensionUrlLaunchTests|BrowserBridgeAvailabilityTests'; Evidence = 'Unit test' }
    )
    Python = @{
        Id = 'voice.worker'; Group = 'Voice'; Evidence = 'Unit test (mocked capture and Google)'
        Expected = 'Existing Python worker unittest reports success and a nonzero count'
        Prerequisite = 'Python with the voice worker dependencies installed'
    }
    Gates = @(
        @{ Id = 'ai.live'; Group = 'AI'; Evidence = 'Live AI provider'; Prerequisite = 'Explicit authorization, isolated credentials, approved budget and a runner that enforces request and spend limits' }
        @{ Id = 'voice.acoustic'; Group = 'Voice'; Evidence = 'Physical acoustic replay'; Prerequisite = 'Explicit authorization and a runner that selects and verifies the built-in laptop speakers and captures only test audio' }
        @{ Id = 'voice.human'; Group = 'Voice'; Evidence = 'Human acceptance'; Prerequisite = 'Human-spoken tests in a consented session' }
        @{ Id = 'packaging.lifecycle'; Group = 'Packaging'; Evidence = 'Installer lifecycle'; Prerequisite = 'Disposable Windows VM and previous-release installer for real install/upgrade/uninstall and startup acceptance' }
    )
}
