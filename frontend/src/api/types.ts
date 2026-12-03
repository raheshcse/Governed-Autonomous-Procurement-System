// These types mirror the backend DTOs in Procurement.Api/Catalogue/CatalogueDtos.cs.
// Enums are serialised as strings by the API. Money is integer cents.

export type SupplierComplianceStatus = 'Pending' | 'Approved' | 'Suspended' | 'Blocked';
export type AttributeDataType = 'Text' | 'Number' | 'YesNo' | 'Choice';

export interface SupplierDto {
  id: number;
  name: string;
  complianceStatus: SupplierComplianceStatus;
  createdAtUtc: string;
  productCount: number;
}

export interface AttributeDefinitionDto {
  id: number;
  key: string;
  label: string;
  dataType: AttributeDataType;
  isRequired: boolean;
  allowedValues: string[] | null;
}

export interface CategoryDto {
  id: number;
  name: string;
  parentCategoryId: number | null;
  productCount: number;
  attributeDefinitions: AttributeDefinitionDto[];
}

export interface CategoryRefDto {
  id: number;
  name: string;
}

export interface SupplierRefDto {
  id: number;
  name: string;
  complianceStatus: SupplierComplianceStatus;
}

export type AttributeValue = string | number | boolean | null;

export interface ProductDto {
  id: number;
  sku: string;
  name: string;
  description: string;
  category: CategoryRefDto;
  supplier: SupplierRefDto;
  unitOfMeasure: string;
  unitPriceCents: number;
  currency: string;
  tracksStock: boolean;
  stockQuantity: number | null;
  isActive: boolean;
  attributes: Record<string, AttributeValue>;
  updatedAtUtc: string;
}

export interface CatalogueData {
  suppliers: SupplierDto[];
  categories: CategoryDto[];
  products: ProductDto[];
}

// ---- Phase 5: procurement agent run (mirrors Procurement.Api.Agent contracts) ----

export type RunStatus = 'ClarificationNeeded' | 'ProposalReady' | 'NoEligibleCandidates' | 'Failed';
export type ValidationStatus = 'Passed' | 'Failed' | 'Unknown' | 'NotApplicable';

export interface ValidationCheck {
  code: string;
  status: ValidationStatus;
  message: string;
}

export interface NormalizedRequest {
  itemDescription: string | null;
  categoryHint: string | null;
  quantity: number | null;
  budgetCents: number | null;
  currency: string | null;
  deliveryLocation: string | null;
  deadline: string | null;
  specifications: string[];
  additionalConstraints: string[];
}

export interface MissingInformation {
  field: string;
  question: string;
}

export interface PlanStep {
  kind: string;
  description: string;
}

export interface ProposalOffer {
  productId: number;
  sku: string;
  productName: string;
  categoryName: string;
  supplierId: number;
  supplierName: string;
  supplierStatus: SupplierComplianceStatus;
  unitOfMeasure: string;
  unitPriceCents: number;
  currency: string;
  tracksStock: boolean;
  stockQuantity: number | null;
  requestedQuantity: number | null;
  subtotalCents: number | null;
  totalCents: number | null;
  passedValidation: boolean;
  checks: ValidationCheck[];
}

export interface ProcurementProposal {
  recommended: ProposalOffer;
  alternatives: ProposalOffer[];
  explanation: string;
  unknowns: string[];
}

export interface ProcurementRunResponse {
  runId: string;
  conversationId: string;
  status: RunStatus;
  message: string;
  originalRequest: string;
  industryCode: string;
  industryName: string;
  normalizedRequest: NormalizedRequest | null;
  missingInformation: MissingInformation[];
  plan: { steps: PlanStep[] } | null;
  proposal: ProcurementProposal | null;
  rejectedCandidates: ProposalOffer[];
  assumptions: string[];
  warnings: string[];
  purchaseOrderCreated: boolean;
  notice: string;
}

export interface ProcurementRunRequest {
  message: string;
  industryCode: string;
  conversationId?: string;
}
