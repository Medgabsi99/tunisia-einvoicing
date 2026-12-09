export type SupportedLocale = 'fr' | 'en';

export interface TranslationCatalog {
  readonly mockBannerExact: string;
  readonly mockBannerFrNote: string;
  readonly appTitle: string;
  readonly skipToContent: string;
  readonly navInvoices: string;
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
  readonly invoicesReadOnlyBadge: string;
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
  readonly paginationSummary: string;
  readonly paginationFirst: string;
  readonly paginationPrev: string;
  readonly paginationNext: string;
  readonly paginationLast: string;

  readonly forbiddenTitle: string;
  readonly forbiddenMessage: string;
  readonly forbiddenBack: string;
}

export const TRANSLATIONS: Readonly<Record<SupportedLocale, TranslationCatalog>> = {
  fr: {
    mockBannerExact: 'MOCK TTN environment – not the real El Fatoora / TTN',
    mockBannerFrNote: 'Environnement de démonstration MOCK TTN — hors système réel El Fatoora / TTN',
    appTitle: 'Facturation Électronique Tunisie',
    skipToContent: 'Aller au contenu principal',
    navInvoices: 'Factures',
    navLogout: 'Déconnexion',
    languageToggleLabel: 'Langue de l’interface',
    languageFr: 'FR',
    languageEn: 'EN',
    roleLabel: 'Rôle',
    roleAdmin: 'Administrateur',
    roleAccountant: 'Comptable',
    roleAuditor: 'Auditeur',

    loginHeading: 'Connexion sécurisée',
    loginSubtitle: 'Authentifiez-vous pour consulter les factures électroniques de votre organisation.',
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
    invoicesReadOnlyBadge: 'Lecture seule (Phase 9A)',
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
    paginationSummary: 'Page {page} sur {totalPages} — {total} document(s)',
    paginationFirst: 'Première',
    paginationPrev: 'Précédente',
    paginationNext: 'Suivante',
    paginationLast: 'Dernière',

    forbiddenTitle: 'Accès non autorisé (403)',
    forbiddenMessage: 'Votre rôle ne dispose pas des autorisations requises pour afficher cette page.',
    forbiddenBack: 'Retour aux factures',
  },
  en: {
    mockBannerExact: 'MOCK TTN environment – not the real El Fatoora / TTN',
    mockBannerFrNote: 'Mock demonstration environment — not connected to production El Fatoora / TTN',
    appTitle: 'Tunisia E-Invoicing',
    skipToContent: 'Skip to main content',
    navInvoices: 'Invoices',
    navLogout: 'Sign out',
    languageToggleLabel: 'Interface language',
    languageFr: 'FR',
    languageEn: 'EN',
    roleLabel: 'Role',
    roleAdmin: 'Admin',
    roleAccountant: 'Accountant',
    roleAuditor: 'Auditor',

    loginHeading: 'Sign in',
    loginSubtitle: 'Authenticate to view electronic invoices for your organization.',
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
    invoicesReadOnlyBadge: 'Read-only (Phase 9A)',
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
    paginationSummary: 'Page {page} of {totalPages} — {total} item(s)',
    paginationFirst: 'First',
    paginationPrev: 'Previous',
    paginationNext: 'Next',
    paginationLast: 'Last',

    forbiddenTitle: 'Access denied (403)',
    forbiddenMessage: 'Your assigned role lacks permission to access this view.',
    forbiddenBack: 'Back to invoices',
  },
};
