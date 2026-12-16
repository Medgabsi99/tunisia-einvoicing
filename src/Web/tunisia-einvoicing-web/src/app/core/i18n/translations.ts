export type SupportedLocale = 'fr' | 'en';

export interface TranslationCatalog {
  readonly mockBannerExact: string;
  readonly mockBannerFrNote: string;
  readonly appTitle: string;
  readonly skipToContent: string;
  readonly navInvoices: string;
  readonly navTenantProfile: string;
  readonly navAudit: string;
  readonly navLogout: string;
  readonly languageToggleLabel: string;
  readonly languageFr: string;
  readonly languageEn: string;
  readonly roleLabel: string;
  readonly roleAdmin: string;
  readonly roleAccountant: string;
  readonly roleAuditor: string;

  readonly loginHeading: string;
  readonly loginSubtitle: string;
  readonly loginEmailLabel: string;
  readonly loginEmailPlaceholder: string;
  readonly loginPasswordLabel: string;
  readonly loginSubmit: string;
  readonly loginSubmitting: string;
  readonly loginSessionNote: string;
  readonly loginEmailRequired: string;
  readonly loginEmailInvalid: string;
  readonly loginPasswordRequired: string;

  readonly invoicesTitle: string;
  readonly invoicesSubtitle: string;
  readonly invoicesCreateDraft: string;
  readonly filterStatusLabel: string;
  readonly filterKindLabel: string;
  readonly filterCustomerLabel: string;
  readonly filterCustomerPlaceholder: string;
  readonly filterAllOption: string;
  readonly filterApply: string;
  readonly filterReset: string;
  readonly pageSizeLabel: string;

  readonly tableCaption: string;
  readonly colNumber: string;
  readonly colKind: string;
  readonly colStatus: string;
  readonly colIssueDate: string;
  readonly colCustomer: string;
  readonly colExclTax: string;
  readonly colVat: string;
  readonly colTotalTtc: string;
  readonly colTtnRef: string;
  readonly colActions: string;
  readonly viewDetailAction: string;
  readonly draftUnnumbered: string;
  readonly kindInvoice: string;
  readonly kindCreditNote: string;

  readonly statusDraft: string;
  readonly statusIssued: string;
  readonly statusSigned: string;
  readonly statusSubmitted: string;
  readonly statusRegistered: string;
  readonly statusRejected: string;

  readonly stateLoading: string;
  readonly stateEmpty: string;
  readonly stateRetry: string;
  readonly stateBackToList: string;
  readonly paginationSummary: string;
  readonly paginationFirst: string;
  readonly paginationPrev: string;
  readonly paginationNext: string;
  readonly paginationLast: string;

  readonly detailTitle: string;
  readonly detailSupplierSection: string;
  readonly detailCustomerSection: string;
  readonly detailMetadataSection: string;
  readonly detailLinesSection: string;
  readonly detailTotalsSection: string;
  readonly detailVatBreakdownTitle: string;
  readonly detailLegalName: string;
  readonly detailMatriculeFiscal: string;
  readonly detailAddress: string;
  readonly detailIssuedAt: string;
  readonly detailSignedAt: string;
  readonly detailSubmittedAt: string;
  readonly detailRegisteredAt: string;
  readonly detailOriginalInvoice: string;
  readonly detailContentHash: string;
  readonly detailRejectionCode: string;
  readonly detailEtagLabel: string;
  readonly lineDescription: string;
  readonly lineQty: string;
  readonly lineUnitPrice: string;
  readonly lineVatRate: string;
  readonly lineNetAmount: string;
  readonly lineVatAmount: string;
  readonly totalsTaxableBase: string;
  readonly totalsFiscalStamp: string;

  readonly actionsSectionTitle: string;
  readonly actionEditDraft: string;
  readonly actionIssue: string;
  readonly actionSign: string;
  readonly actionSubmit: string;
  readonly actionBusy: string;
  readonly confirmTitle: string;
  readonly confirmIssueBody: string;
  readonly confirmSignBody: string;
  readonly confirmSubmitBody: string;
  readonly confirmProceed: string;
  readonly confirmCancel: string;
  readonly readOnlyAuditorNote: string;

  readonly submissionSectionTitle: string;
  readonly submissionStateLabel: string;
  readonly submissionAttemptsLabel: string;
  readonly submissionNextAttemptLabel: string;
  readonly submissionLastErrorLabel: string;
  readonly submissionPollingActive: string;
  readonly submissionPollingTimeout: string;
  readonly submissionRefreshBtn: string;
  readonly submissionStatePending: string;
  readonly submissionStateInFlight: string;
  readonly submissionStateSucceeded: string;
  readonly submissionStateRejected: string;
  readonly submissionStateDeadLettered: string;

  readonly downloadsSectionTitle: string;
  readonly downloadPdfBtn: string;
  readonly downloadXmlBtn: string;
  readonly downloadReceiptBtn: string;
  readonly downloadBusy: string;
  readonly downloadSuccessPrefix: string;
  readonly downloadMockProfileLabel: string;
  readonly downloadMockNoticeLabel: string;
  readonly downloadDocProfileLabel: string;

  readonly formCreateTitle: string;
  readonly formEditTitle: string;
  readonly formAuthoritativeHint: string;
  readonly formIssueDateLabel: string;
  readonly formCustomerSection: string;
  readonly formCustomerNameLabel: string;
  readonly formCustomerAddressLabel: string;
  readonly formCustomerMfLabel: string;
  readonly formMfHint: string;
  readonly formLinesSection: string;
  readonly formAddLine: string;
  readonly formRemoveLine: string;
  readonly formLineCountLabel: string;
  readonly formSaveCreate: string;
  readonly formSaveUpdate: string;
  readonly formSaving: string;
  readonly formReloadLatest: string;
  readonly formNotDraftNotice: string;
  readonly formConcurrencyBanner: string;
  readonly formLineLimitReached: string;
  readonly formErrIssueDate: string;
  readonly formErrCustomerName: string;
  readonly formErrCustomerAddress: string;
  readonly formErrMfFormat: string;
  readonly formErrLineDesc: string;
  readonly formErrLineQty: string;
  readonly formErrLinePrice: string;
  readonly formErrLineVat: string;

  readonly auditTitle: string;
  readonly auditSubtitle: string;
  readonly auditEntityTypeLabel: string;
  readonly auditEntityTypePlaceholder: string;
  readonly auditEntityIdLabel: string;
  readonly auditEntityIdPlaceholder: string;
  readonly auditTableCaption: string;
  readonly auditColTimestamp: string;
  readonly auditColAction: string;
  readonly auditColEntity: string;
  readonly auditColDetails: string;
  readonly auditEmpty: string;
  readonly auditVerifyBtn: string;
  readonly auditVerifying: string;
  readonly auditVerifyValid: string;
  readonly auditVerifyInvalid: string;
  readonly auditVerifyCountLabel: string;
  readonly auditVerifyRangeLabel: string;
  readonly auditVerifyHeadHashLabel: string;
  readonly auditVerifyBrokenSeqLabel: string;
  readonly auditVerifyReasonLabel: string;

  readonly tenantProfileTitle: string;
  readonly tenantProfileSubtitle: string;
  readonly tenantProfileMissingNotice: string;
  readonly tenantProfileReadOnlyNotice: string;
  readonly tenantProfileSave: string;
  readonly tenantProfileSaving: string;
  readonly tenantProfileSaved: string;
  readonly tenantProfileMatriculeLockedHint: string;
  readonly tenantProfileUpdatedAt: string;

  readonly forbiddenTitle: string;
  readonly forbiddenMessage: string;
  readonly forbiddenBack: string;
  readonly notFoundTitle: string;
  readonly notFoundMessage: string;
  readonly notFoundBackInvoices: string;
  readonly notFoundBackLogin: string;
}

export const TRANSLATIONS: Readonly<Record<SupportedLocale, TranslationCatalog>> = {
  fr: {
    mockBannerExact: 'MOCK TTN environment – not the real El Fatoora / TTN',
    mockBannerFrNote: 'Environnement de démonstration MOCK TTN — hors système réel El Fatoora / TTN',
    appTitle: 'Facturation Électronique Tunisie',
    skipToContent: 'Aller au contenu principal',
    navInvoices: 'Factures',
    navTenantProfile: 'Profil fournisseur',
    navAudit: 'Audit',
    navLogout: 'Déconnexion',
    languageToggleLabel: 'Langue de l’interface',
    languageFr: 'FR',
    languageEn: 'EN',
    roleLabel: 'Rôle',
    roleAdmin: 'Administrateur',
    roleAccountant: 'Comptable',
    roleAuditor: 'Auditeur',

    loginHeading: 'Connexion sécurisée',
    loginSubtitle: 'Authentifiez-vous pour gérer et consulter les factures électroniques de votre organisation.',
    loginEmailLabel: 'Adresse e-mail professionnelle',
    loginEmailPlaceholder: 'utilisateur@entreprise.tn',
    loginPasswordLabel: 'Mot de passe',
    loginSubmit: 'Se connecter',
    loginSubmitting: 'Connexion en cours…',
    loginSessionNote: 'Le jeton d’accès est conservé uniquement en mémoire pendant la session ouverte (un rechargement complet nécessite une reconnexion).',
    loginEmailRequired: 'L’adresse e-mail est requise.',
    loginEmailInvalid: 'Veuillez saisir une adresse e-mail valide.',
    loginPasswordRequired: 'Le mot de passe est requis.',

    invoicesTitle: 'Registre des factures',
    invoicesSubtitle: 'Consultation paginée côté serveur (montants exprimés en TND à 3 décimales).',
    invoicesCreateDraft: 'Nouveau brouillon',
    filterStatusLabel: 'Statut',
    filterKindLabel: 'Type',
    filterCustomerLabel: 'Client',
    filterCustomerPlaceholder: 'Rechercher par nom client…',
    filterAllOption: 'Tous',
    filterApply: 'Filtrer',
    filterReset: 'Réinitialiser',
    pageSizeLabel: 'Lignes par page',

    tableCaption: 'Liste des factures et avoirs du locataire',
    colNumber: 'Numéro légal',
    colKind: 'Type',
    colStatus: 'Statut',
    colIssueDate: 'Date d’émission',
    colCustomer: 'Client',
    colExclTax: 'Total HT (TND)',
    colVat: 'TVA (TND)',
    colTotalTtc: 'Total TTC (TND)',
    colTtnRef: 'Référence TTN (MOCK)',
    colActions: 'Détails',
    viewDetailAction: 'Ouvrir',
    draftUnnumbered: 'Brouillon non numéroté',
    kindInvoice: 'Facture',
    kindCreditNote: 'Avoir',

    statusDraft: 'Brouillon',
    statusIssued: 'Émise',
    statusSigned: 'Signée',
    statusSubmitted: 'Soumise',
    statusRegistered: 'Enregistrée',
    statusRejected: 'Rejetée',

    stateLoading: 'Chargement des factures…',
    stateEmpty: 'Aucune facture ne correspond aux critères sélectionnés.',
    stateRetry: 'Réessayer',
    stateBackToList: 'Retour aux factures',
    paginationSummary: 'Page {page} sur {totalPages} — {total} document(s)',
    paginationFirst: 'Première',
    paginationPrev: 'Précédente',
    paginationNext: 'Suivante',
    paginationLast: 'Dernière',

    detailTitle: 'Détail de la facture',
    detailSupplierSection: 'Fournisseur (instantané à la création)',
    detailCustomerSection: 'Client',
    detailMetadataSection: 'Cycle de vie & références',
    detailLinesSection: 'Lignes de facturation',
    detailTotalsSection: 'Totaux & ventilation TVA',
    detailVatBreakdownTitle: 'Ventilation par taux de TVA',
    detailLegalName: 'Raison sociale',
    detailMatriculeFiscal: 'Matricule fiscal',
    detailAddress: 'Adresse',
    detailIssuedAt: 'Émise le',
    detailSignedAt: 'Signée le',
    detailSubmittedAt: 'Soumise le',
    detailRegisteredAt: 'Enregistrée le',
    detailOriginalInvoice: 'Facture d’origine',
    detailContentHash: 'Empreinte métier (SHA-256)',
    detailRejectionCode: 'Motif / code de rejet',
    detailEtagLabel: 'ETag de concurrence',
    lineDescription: 'Désignation',
    lineQty: 'Quantité',
    lineUnitPrice: 'PU HT (TND)',
    lineVatRate: 'Taux TVA',
    lineNetAmount: 'Net HT (TND)',
    lineVatAmount: 'Montant TVA (TND)',
    totalsTaxableBase: 'Base taxable (TND)',
    totalsFiscalStamp: 'Timbre fiscal (TND)',

    actionsSectionTitle: 'Actions sur le document',
    actionEditDraft: 'Modifier le brouillon',
    actionIssue: 'Émettre la facture',
    actionSign: 'Signer le document',
    actionSubmit: 'Soumettre à TTN (MOCK)',
    actionBusy: 'Traitement en cours…',
    confirmTitle: 'Confirmation d’action irréversible',
    confirmIssueBody: 'L’émission attribue un numéro légal séquentiel irréversible et fige le document. Continuer ?',
    confirmSignBody: 'La signature génère le document XML signé provisoire (non XAdES réel). Cette action est irréversible. Continuer ?',
    confirmSubmitBody: 'La soumission envoie ce document vers la file d’attente MOCK TTN (hors TTN réel). Cette action est irréversible. Continuer ?',
    confirmProceed: 'Confirmer',
    confirmCancel: 'Annuler',
    readOnlyAuditorNote: 'Mode lecture seule (Auditeur) — aucune action de création ou d’état disponible.',

    submissionSectionTitle: 'Suivi de soumission MOCK TTN',
    submissionStateLabel: 'État de soumission',
    submissionAttemptsLabel: 'Tentatives',
    submissionNextAttemptLabel: 'Prochaine tentative',
    submissionLastErrorLabel: 'Dernier code erreur',
    submissionPollingActive: 'Actualisation automatique en cours…',
    submissionPollingTimeout: 'La soumission est toujours en attente — veuillez actualiser manuellement.',
    submissionRefreshBtn: 'Actualiser le statut',
    submissionStatePending: 'En attente',
    submissionStateInFlight: 'En cours d’envoi',
    submissionStateSucceeded: 'Acceptée (MOCK)',
    submissionStateRejected: 'Rejetée',
    submissionStateDeadLettered: 'Échec définitif (Dead-Letter)',

    downloadsSectionTitle: 'Documents & justificatifs téléchargeables',
    downloadPdfBtn: 'Télécharger le PDF (QR MOCK)',
    downloadXmlBtn: 'Télécharger le XML signé',
    downloadReceiptBtn: 'Télécharger le reçu MOCK',
    downloadBusy: 'Téléchargement…',
    downloadSuccessPrefix: 'Fichier téléchargé :',
    downloadMockProfileLabel: 'Profil MOCK TTN',
    downloadMockNoticeLabel: 'Mention serveur',
    downloadDocProfileLabel: 'Profil document',

    formCreateTitle: 'Nouveau brouillon de facture',
    formEditTitle: 'Modifier le brouillon',
    formAuthoritativeHint: 'Les contrôles ci-dessous reflètent les règles serveur ; le serveur reste l’autorité finale lors de l’enregistrement.',
    formIssueDateLabel: 'Date d’émission',
    formCustomerSection: 'Informations client',
    formCustomerNameLabel: 'Nom / Raison sociale du client',
    formCustomerAddressLabel: 'Adresse du client',
    formCustomerMfLabel: 'Matricule fiscal client (optionnel)',
    formMfHint: 'Format tunisien attendu : NNNNNNN/K/V/C/EEE (ex. 1234567/A/A/M/000) ou 13 caractères compacts.',
    formLinesSection: 'Lignes de facturation',
    formAddLine: 'Ajouter une ligne',
    formRemoveLine: 'Supprimer',
    formLineCountLabel: '{count} / 500 lignes',
    formSaveCreate: 'Enregistrer le brouillon',
    formSaveUpdate: 'Mettre à jour le brouillon',
    formSaving: 'Enregistrement…',
    formReloadLatest: 'Recharger la dernière version',
    formNotDraftNotice: 'Seules les factures à l’état Brouillon peuvent être modifiées.',
    formConcurrencyBanner: 'Conflit de version détecté (If-Match / ETag). Rechargez la facture avant de réessayer.',
    formLineLimitReached: 'La limite maximale de 500 lignes par facture est atteinte.',
    formErrIssueDate: 'Date requise au format AAAA-MM-JJ (année 2000–2999).',
    formErrCustomerName: 'Nom client requis (max 200 caractères).',
    formErrCustomerAddress: 'Adresse client requise (max 250 caractères).',
    formErrMfFormat: 'Format matricule fiscal invalide (NNNNNNN/K/V/C/EEE ou 13 caractères).',
    formErrLineDesc: 'Désignation requise (max 500 caractères).',
    formErrLineQty: 'Quantité > 0, max 3 décimales.',
    formErrLinePrice: 'Prix unitaire HT >= 0, max 3 décimales.',
    formErrLineVat: 'Taux de TVA requis (entre 0 et 1, max 3 décimales).',

    auditTitle: 'Journal d’audit immuable',
    auditSubtitle: 'Piste d’audit append-only par locataire et vérification indépendante de la chaîne SHA-256.',
    auditEntityTypeLabel: 'Type d’entité',
    auditEntityTypePlaceholder: 'ex. Invoice, TenantProfile, User',
    auditEntityIdLabel: 'ID entité',
    auditEntityIdPlaceholder: 'UUID exact…',
    auditTableCaption: 'Entrées du journal d’audit du locataire',
    auditColTimestamp: 'Horodatage UTC',
    auditColAction: 'Action',
    auditColEntity: 'Entité',
    auditColDetails: 'Détails',
    auditEmpty: 'Aucune entrée d’audit ne correspond aux filtres.',
    auditVerifyBtn: 'Vérifier la chaîne',
    auditVerifying: 'Vérification SHA-256…',
    auditVerifyValid: 'Chaîne valide — intégrité vérifiée',
    auditVerifyInvalid: 'Chaîne invalide — rupture détectée',
    auditVerifyCountLabel: 'Entrées vérifiées',
    auditVerifyRangeLabel: 'Séquence',
    auditVerifyHeadHashLabel: 'Empreinte de tête (Head SHA-256)',
    auditVerifyBrokenSeqLabel: 'Séquence rompue',
    auditVerifyReasonLabel: 'Raison',

    tenantProfileTitle: 'Profil fournisseur du locataire',
    tenantProfileSubtitle: 'Identité légale utilisée dans l’instantané fournisseur de chaque nouveau brouillon.',
    tenantProfileMissingNotice: 'Aucun profil fournisseur n’est encore configuré pour ce locataire.',
    tenantProfileReadOnlyNotice: 'Lecture seule : seul un Administrateur peut créer ou modifier le profil fournisseur.',
    tenantProfileSave: 'Enregistrer le profil',
    tenantProfileSaving: 'Enregistrement…',
    tenantProfileSaved: 'Profil fournisseur enregistré.',
    tenantProfileMatriculeLockedHint: 'Attention : le matricule fiscal devient verrouillé après l’émission de la première facture.',
    tenantProfileUpdatedAt: 'Dernière mise à jour',

    forbiddenTitle: 'Accès non autorisé (403)',
    forbiddenMessage: 'Votre rôle ne dispose pas des autorisations requises pour afficher cette page.',
    forbiddenBack: 'Retour aux factures',
    notFoundTitle: 'Page introuvable (404)',
    notFoundMessage: 'L’itinéraire demandé n’existe pas dans l’application.',
    notFoundBackInvoices: 'Retour aux factures',
    notFoundBackLogin: 'Aller à la connexion',
  },
  en: {
    mockBannerExact: 'MOCK TTN environment – not the real El Fatoora / TTN',
    mockBannerFrNote: 'Mock demonstration environment — not connected to production El Fatoora / TTN',
    appTitle: 'Tunisia E-Invoicing',
    skipToContent: 'Skip to main content',
    navInvoices: 'Invoices',
    navTenantProfile: 'Supplier profile',
    navAudit: 'Audit',
    navLogout: 'Sign out',
    languageToggleLabel: 'Interface language',
    languageFr: 'FR',
    languageEn: 'EN',
    roleLabel: 'Role',
    roleAdmin: 'Admin',
    roleAccountant: 'Accountant',
    roleAuditor: 'Auditor',

    loginHeading: 'Sign in',
    loginSubtitle: 'Authenticate to manage and inspect electronic invoices for your organization.',
    loginEmailLabel: 'Work email',
    loginEmailPlaceholder: 'user@company.tn',
    loginPasswordLabel: 'Password',
    loginSubmit: 'Sign in',
    loginSubmitting: 'Signing in…',
    loginSessionNote: 'Your access token is kept strictly in browser memory for the active tab (a full page reload requires signing in again).',
    loginEmailRequired: 'Email address is required.',
    loginEmailInvalid: 'Please enter a valid email address.',
    loginPasswordRequired: 'Password is required.',

    invoicesTitle: 'Invoices Register',
    invoicesSubtitle: 'Server-side paged list (all monetary amounts displayed in TND with 3 decimal places).',
    invoicesCreateDraft: 'Create Draft',
    filterStatusLabel: 'Status',
    filterKindLabel: 'Kind',
    filterCustomerLabel: 'Customer',
    filterCustomerPlaceholder: 'Search customer name…',
    filterAllOption: 'All',
    filterApply: 'Apply filters',
    filterReset: 'Reset',
    pageSizeLabel: 'Rows per page',

    tableCaption: 'Tenant invoices and credit notes list',
    colNumber: 'Legal number',
    colKind: 'Kind',
    colStatus: 'Status',
    colIssueDate: 'Issue date',
    colCustomer: 'Customer',
    colExclTax: 'Net Excl. Tax (TND)',
    colVat: 'VAT (TND)',
    colTotalTtc: 'Total Payable (TND)',
    colTtnRef: 'TTN Reference (MOCK)',
    colActions: 'Detail',
    viewDetailAction: 'Open',
    draftUnnumbered: 'Unnumbered draft',
    kindInvoice: 'Invoice',
    kindCreditNote: 'Credit note',

    statusDraft: 'Draft',
    statusIssued: 'Issued',
    statusSigned: 'Signed',
    statusSubmitted: 'Submitted',
    statusRegistered: 'Registered',
    statusRejected: 'Rejected',

    stateLoading: 'Loading invoices…',
    stateEmpty: 'No invoices match the current filter criteria.',
    stateRetry: 'Retry',
    stateBackToList: 'Back to invoices',
    paginationSummary: 'Page {page} of {totalPages} — {total} item(s)',
    paginationFirst: 'First',
    paginationPrev: 'Previous',
    paginationNext: 'Next',
    paginationLast: 'Last',

    detailTitle: 'Invoice Detail',
    detailSupplierSection: 'Supplier (snapshotted at draft time)',
    detailCustomerSection: 'Customer',
    detailMetadataSection: 'Lifecycle & References',
    detailLinesSection: 'Line Items',
    detailTotalsSection: 'Totals & VAT Breakdown',
    detailVatBreakdownTitle: 'Breakdown by VAT Rate',
    detailLegalName: 'Legal name',
    detailMatriculeFiscal: 'Matricule Fiscal',
    detailAddress: 'Address',
    detailIssuedAt: 'Issued at',
    detailSignedAt: 'Signed at',
    detailSubmittedAt: 'Submitted at',
    detailRegisteredAt: 'Registered at',
    detailOriginalInvoice: 'Original invoice',
    detailContentHash: 'Business hash (SHA-256)',
    detailRejectionCode: 'Rejection code',
    detailEtagLabel: 'Concurrency ETag',
    lineDescription: 'Description',
    lineQty: 'Quantity',
    lineUnitPrice: 'Unit Price (TND)',
    lineVatRate: 'VAT Rate',
    lineNetAmount: 'Net Amount (TND)',
    lineVatAmount: 'VAT Amount (TND)',
    totalsTaxableBase: 'Taxable base (TND)',
    totalsFiscalStamp: 'Fiscal stamp (TND)',

    actionsSectionTitle: 'Document Actions',
    actionEditDraft: 'Edit Draft',
    actionIssue: 'Issue Invoice',
    actionSign: 'Sign Document',
    actionSubmit: 'Submit to MOCK TTN',
    actionBusy: 'Processing…',
    confirmTitle: 'Confirm Irreversible Action',
    confirmIssueBody: 'Issuing allocates an irreversible sequential legal number and locks business content. Proceed?',
    confirmSignBody: 'Signing creates the interim signed XML document (not real qualified XAdES). This action is irreversible. Proceed?',
    confirmSubmitBody: 'Submitting queues this document for asynchronous delivery to the MOCK TTN gateway (not real TTN). Proceed?',
    confirmProceed: 'Confirm',
    confirmCancel: 'Cancel',
    readOnlyAuditorNote: 'Read-only Auditor access — write and state-transition actions are unavailable.',

    submissionSectionTitle: 'MOCK TTN Submission Status',
    submissionStateLabel: 'Submission state',
    submissionAttemptsLabel: 'Attempts',
    submissionNextAttemptLabel: 'Next attempt at',
    submissionLastErrorLabel: 'Last error code',
    submissionPollingActive: 'Polling for updates…',
    submissionPollingTimeout: 'Submission is still pending — please refresh manually.',
    submissionRefreshBtn: 'Refresh status',
    submissionStatePending: 'Pending',
    submissionStateInFlight: 'In flight',
    submissionStateSucceeded: 'Succeeded (MOCK)',
    submissionStateRejected: 'Rejected',
    submissionStateDeadLettered: 'Dead-lettered',

    downloadsSectionTitle: 'Downloadable Documents & Receipts',
    downloadPdfBtn: 'Download PDF (MOCK QR)',
    downloadXmlBtn: 'Download Signed XML',
    downloadReceiptBtn: 'Download MOCK Receipt',
    downloadBusy: 'Downloading…',
    downloadSuccessPrefix: 'Downloaded:',
    downloadMockProfileLabel: 'MOCK TTN Profile',
    downloadMockNoticeLabel: 'Server notice',
    downloadDocProfileLabel: 'Document profile',

    formCreateTitle: 'New Draft Invoice',
    formEditTitle: 'Edit Draft Invoice',
    formAuthoritativeHint: 'Client validation mirrors server limits for quick feedback; the API remains authoritative on save.',
    formIssueDateLabel: 'Issue date',
    formCustomerSection: 'Customer Information',
    formCustomerNameLabel: 'Customer legal name',
    formCustomerAddressLabel: 'Customer address',
    formCustomerMfLabel: 'Customer Matricule Fiscal (optional)',
    formMfHint: 'Expected Tunisian format: NNNNNNN/K/V/C/EEE (e.g. 1234567/A/A/M/000) or 13 compact characters.',
    formLinesSection: 'Invoice Lines',
    formAddLine: 'Add line',
    formRemoveLine: 'Remove',
    formLineCountLabel: '{count} / 500 lines',
    formSaveCreate: 'Create Draft',
    formSaveUpdate: 'Save Changes',
    formSaving: 'Saving…',
    formReloadLatest: 'Reload latest version',
    formNotDraftNotice: 'Only invoices in Draft status can be edited.',
    formConcurrencyBanner: 'Concurrency mismatch detected (If-Match / ETag). Reload the latest invoice before saving.',
    formLineLimitReached: 'Maximum limit of 500 invoice lines reached.',
    formErrIssueDate: 'Issue date must be YYYY-MM-DD (year 2000–2999).',
    formErrCustomerName: 'Customer name is required (max 200 chars).',
    formErrCustomerAddress: 'Customer address is required (max 250 chars).',
    formErrMfFormat: 'Invalid Matricule Fiscal format (NNNNNNN/K/V/C/EEE or 13 compact chars).',
    formErrLineDesc: 'Description is required (max 500 chars).',
    formErrLineQty: 'Quantity must be > 0 with at most 3 decimals.',
    formErrLinePrice: 'Unit price must be >= 0 with at most 3 decimals.',
    formErrLineVat: 'VAT rate must be between 0 and 1 with at most 3 decimals.',

    auditTitle: 'Immutable Audit Trail',
    auditSubtitle: 'Tenant-scoped append-only audit log and independent SHA-256 hash-chain verification.',
    auditEntityTypeLabel: 'Entity type',
    auditEntityTypePlaceholder: 'e.g. Invoice, TenantProfile, User',
    auditEntityIdLabel: 'Entity ID',
    auditEntityIdPlaceholder: 'Exact entity UUID…',
    auditTableCaption: 'Tenant audit log entries',
    auditColTimestamp: 'UTC Timestamp',
    auditColAction: 'Action',
    auditColEntity: 'Entity',
    auditColDetails: 'Details',
    auditEmpty: 'No audit entries match the current filters.',
    auditVerifyBtn: 'Verify chain',
    auditVerifying: 'Verifying SHA-256 chain…',
    auditVerifyValid: 'Chain valid — integrity verified',
    auditVerifyInvalid: 'Chain invalid — discrepancy detected',
    auditVerifyCountLabel: 'Verified entries',
    auditVerifyRangeLabel: 'Sequence range',
    auditVerifyHeadHashLabel: 'Head hash (SHA-256)',
    auditVerifyBrokenSeqLabel: 'Broken sequence',
    auditVerifyReasonLabel: 'Failure reason',

    tenantProfileTitle: 'Tenant Supplier Profile',
    tenantProfileSubtitle: 'Legal issuer identity snapshotted into each newly created or updated draft.',
    tenantProfileMissingNotice: 'No supplier profile has been configured yet for this tenant.',
    tenantProfileReadOnlyNotice: 'Read-only: only an Admin user can create or modify the tenant supplier profile.',
    tenantProfileSave: 'Save Profile',
    tenantProfileSaving: 'Saving…',
    tenantProfileSaved: 'Tenant supplier profile saved.',
    tenantProfileMatriculeLockedHint: 'Note: Matricule Fiscal locks permanently after your first issued document.',
    tenantProfileUpdatedAt: 'Last updated',

    forbiddenTitle: 'Access denied (403)',
    forbiddenMessage: 'Your assigned role lacks permission to access this view.',
    forbiddenBack: 'Back to invoices',
    notFoundTitle: 'Page not found (404)',
    notFoundMessage: 'The requested application route does not exist.',
    notFoundBackInvoices: 'Back to invoices',
    notFoundBackLogin: 'Go to sign in',
  },
};
